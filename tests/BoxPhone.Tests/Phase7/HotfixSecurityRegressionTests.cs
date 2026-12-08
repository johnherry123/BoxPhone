// ===========================================================================
// BoxPhone.Tests.Phase7 — HotfixSecurityRegressionTests
//
// Acceptance regression suite for Part 1 Security Hotfixes:
//   (a) forceRotate ALWAYS executes `am force-stop` BEFORE RotateIpAsync and
//       BEFORE HardKillSwitch is released.
//   (b) Outbound IP with `"hosting": true` or Datacenter ASN is blocked 100%
//       and keeps HardKillSwitch strictly Active.
//   (c) Production environment blocks silent fallback to VpnApkBootstrapper
//       (sockstun.apk) AND blocks DirectPcUpstreamProxy.
// ===========================================================================
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Tests.Helpers;
using BoxPhone.Android.Bootstrapping;

namespace BoxPhone.Tests.Phase7;

public sealed class HotfixSecurityRegressionTests
{
    private static async Task<Socket> CreateLoopbackIpApiSocketAsync(string jsonPayload)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        var serverSocket = await acceptTask;
        listener.Stop();

        _ = Task.Run(async () =>
        {
            using (serverSocket)
            {
                await using var stream = new NetworkStream(serverSocket, ownsSocket: false);
                byte[] reqBuf = new byte[1024];
                _ = await stream.ReadAsync(reqBuf);

                byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonPayload);
                string header =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: application/json; charset=utf-8\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                await stream.WriteAsync(bodyBytes);
                await stream.FlushAsync();
            }
        });

        return client;
    }

    // -----------------------------------------------------------------------
    // (a) forceRotate ALWAYS calls `am force-stop` BEFORE RotateIpAsync and
    //     BEFORE HardKillSwitch.Release
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ForceRotate_AlwaysCallsForceStop_BeforeRotateIp_AndBeforeReleasingHardKillSwitch()
    {
        const string serial = "HOTFIX-ROT-001";
        var orderedEvents = new List<string>();

        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id          = "prx-vn-01",
                Name        = "VN Viettel 1",
                Type        = "ExternalSocks5",
                Host        = "127.0.0.1",
                Port        = 10801,
                RotationUrl = "http://127.0.0.1/rotate"
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial          = serial,
                AssignedProxyId = "prx-vn-01",
                TargetPackage   = "com.shopee.vn",
                LastKnownIp     = "118.69.10.10",
                NetworkMode     = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.EnsureDeviceRegistered(serial);
        killSwitch.Release(serial); // Simulate previously active session

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            killSwitch);
        actor.MarkBootstrapped();
        supervisor.Register(actor);

        const string cleanIpApiJson = """
        {
          "status": "success",
          "countryCode": "VN",
          "timezone": "Asia/Ho_Chi_Minh",
          "isp": "Viettel Group",
          "org": "Viettel Corporation",
          "as": "AS7552 Viettel Group",
          "hosting": false,
          "proxy": false,
          "query": "171.224.55.66"
        }
        """;

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                orderedEvents.Add("RotateIpAsync");
                killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
                    because: "HardKillSwitch must already be Active during RotateIpAsync");
                return ValueTask.FromResult(new IpRotationResult(
                    true, "171.224.55.66", "118.69.10.10", "AS7552", "Viettel Group", true, 22, "Asia/Ho_Chi_Minh"));
            });
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(cleanIpApiJson)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var coordinator = new PcUsbNetworkCoordinator(
            scopeFactory:               sp.GetRequiredService<IServiceScopeFactory>(),
            loggerFactory:              Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch:                 killSwitch,
            supervisor:                 supervisor,
            log:                        TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback:   false,
            shellExecutorOverride:      (_, cmd, _) =>
            {
                if (cmd.Contains("am force-stop", StringComparison.Ordinal))
                {
                    orderedEvents.Add($"Shell:{cmd}");
                    killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
                        because: "HardKillSwitch must be Active BEFORE am force-stop runs");
                }
                return ValueTask.FromResult(string.Empty);
            },
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride:       proxyFactory,
            pcWanIpOverride:            _ => Task.FromResult("14.161.99.99"),
            killSwitchObserver:         (_, state) => orderedEvents.Add($"KillSwitch:{state}"));

        var result = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
            serial, requestedMode: "pc-proxy", forceRotate: true);

        result.Success.Should().BeTrue();
        result.PublicIp.Should().Be("171.224.55.66");

        int engageIdx    = orderedEvents.IndexOf("KillSwitch:Active");
        int forceStopIdx = orderedEvents.FindIndex(e => e.StartsWith("Shell:am force-stop com.shopee.vn", StringComparison.Ordinal));
        int rotateIdx    = orderedEvents.IndexOf("RotateIpAsync");
        int releaseIdx   = orderedEvents.LastIndexOf("KillSwitch:Released");

        engageIdx.Should().BeGreaterThanOrEqualTo(0);
        forceStopIdx.Should().BeGreaterThan(engageIdx, because: "am force-stop must execute after HardKillSwitch is engaged");
        rotateIdx.Should().BeGreaterThan(forceStopIdx, because: "RotateIpAsync must execute after am force-stop + 800ms settle");
        releaseIdx.Should().BeGreaterThan(rotateIdx, because: "HardKillSwitch must NEVER be released before am force-stop and clean IP verification");
    }

    // -----------------------------------------------------------------------
    // (b) IP with "hosting": true or Datacenter ASN is blocked 100%
    // -----------------------------------------------------------------------
    [Theory]
    [InlineData(true,  "AS7552 Viettel Group",      "Viettel Group",     "103.99.88.77")]
    [InlineData(false, "AS16509 Amazon.com, Inc.",  "Amazon Data Services", "52.77.12.34")]
    public async Task HostingTrue_Or_DatacenterAsn_IsBlocked100Percent_AndKeepsHardKillSwitchLocked(
        bool hostingFlag, string asnField, string ispField, string candidateIp)
    {
        string serial = $"HOTFIX-HOST-{Guid.NewGuid():N}"[..20];

        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id   = "prx-bad",
                Name = "Dirty Proxy",
                Type = "ExternalSocks5",
                Host = "127.0.0.1",
                Port = 10802
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial          = serial,
                AssignedProxyId = "prx-bad",
                NetworkMode     = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        string dirtyJson = $$"""
        {
          "status": "success",
          "countryCode": "VN",
          "timezone": "Asia/Ho_Chi_Minh",
          "isp": "{{ispField}}",
          "org": "{{ispField}}",
          "as": "{{asnField}}",
          "hosting": {{(hostingFlag ? "true" : "false")}},
          "proxy": false,
          "query": "{{candidateIp}}"
        }
        """;

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(dirtyJson)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());

        var coordinator = new PcUsbNetworkCoordinator(
            scopeFactory:               sp.GetRequiredService<IServiceScopeFactory>(),
            loggerFactory:              Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch:                 killSwitch,
            supervisor:                 supervisor,
            log:                        TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback:   false,
            shellExecutorOverride:      (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride:       proxyFactory,
            pcWanIpOverride:            _ => Task.FromResult("14.161.1.1"));

        var res = await coordinator.ApplyAndVerifyDeviceNetworkAsync(serial, forceRotate: false);

        res.Success.Should().BeFalse(because: "hosting=true or datacenter ASN must be rejected 100%");
        res.PublicIp.Should().BeEmpty();
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
            because: "HardKillSwitch must remain strictly locked when ASN/Hosting validation fails");
    }

    // -----------------------------------------------------------------------
    // (c) Production blocks VpnApkBootstrapper fallback AND DirectPcUpstreamProxy
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ProductionEnvironment_BlocksDirectPcUpstreamProxy_And_BlocksUnrootedVpnApkFallback()
    {
        // 1. DirectPcUpstreamProxy MUST throw InvalidOperationException in Production even if flag=true,
        //    and MUST throw in Development if flag=false.
        Action prodAttempt = () => _ = new DirectPcUpstreamProxy(
            allowUnsafePcDirectNetwork: true,
            environmentName:            "Production");
        prodAttempt.Should().Throw<InvalidOperationException>();

        Action devDefaultAttempt = () => _ = new DirectPcUpstreamProxy(
            allowUnsafePcDirectNetwork: false,
            environmentName:            "Development");
        devDefaultAttempt.Should().Throw<InvalidOperationException>();

        // 2. Verify RootTProxyBootstrapper generates GID 23333 sing-box redirect + UDP non-53 REJECT rules
        string singBoxCfg = RootTProxyBootstrapper.BuildSingBoxConfigJson();
        singBoxCfg.Should().Contain("\"type\": \"redirect\"");
        singBoxCfg.Should().Contain("10888");
        singBoxCfg.Should().Contain("10853");
        singBoxCfg.Should().Contain("\"udp_over_tcp\": true");

        string rootScript = RootTProxyBootstrapper.BuildBootstrapRootScript();
        rootScript.Should().Contain("ip link del bp0");
        rootScript.Should().NotContain("ip link add bp0");
        rootScript.Should().Contain("dummy0");
        rootScript.Should().Contain("ip route replace default dev dummy0");
        rootScript.Should().Contain("--gid-owner 23333 ! -o lo -j REJECT");
        rootScript.Should().Contain("--gid-owner 23333 -j RETURN");
        rootScript.Should().Contain("-p udp --sport 68 --dport 67 -j RETURN");
        rootScript.Should().Contain("-p udp ! --dport 53 -j REJECT --reject-with icmp-port-unreachable");
        rootScript.Should().Contain("chmod 750 /data/local/tmp/sing-box");

        string ksScript = HardKillSwitch.BuildAndroidFilterFailClosedScript();
        ksScript.Should().Contain("-p udp --sport 68 --dport 67 -j ACCEPT");

        string stealthRootCmd = RootTProxyBootstrapper.BuildStealthRootProtectionCommand(["com.shopee.vn"]);
        stealthRootCmd.Should().Contain("com.shopee.feniks.syntax");
        stealthRootCmd.Should().Contain("com.shopee.vn:wvvvuvww");
        stealthRootCmd.Should().Contain("ro.boot.verifiedbootstate green");

        // 3. When RootTProxyBootstrapper fails in Production (allowUnrootedVpnFallback: false),
        //    PcUsbNetworkCoordinator MUST fail closed and keep HardKillSwitch Active (never installing sockstun.apk).
        const string serial = "HOTFIX-PROD-TUNNEL";
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id = "prx-1", Name = "P1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 1080
            });
            db.Devices.Add(new DeviceEntity { Serial = serial, AssignedProxyId = "prx-1" });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());

        // Fake local ADB server returning UID!=0 (unrooted device) so RootTProxyBootstrapper returns false
        using var fakeAdbServer = new MockTcpServer();
        var adbCommands = new List<string>();
        var adbServeTask = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await fakeAdbServer.AcceptAsync(); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        byte[] buf = new byte[512];
                        while (true)
                        {
                            int n;
                            try { n = await stream.ReadAsync(buf); } catch { break; }
                            if (n <= 0) break;
                            string cmd = Encoding.UTF8.GetString(buf, 0, n);
                            lock (adbCommands) adbCommands.Add(cmd);

                            await stream.WriteAsync("OKAY"u8.ToArray());
                            if (cmd.Contains("shell:", StringComparison.Ordinal))
                            {
                                // Simulate lost Root (su returns uid=2000 instead of uid=0)
                                await stream.WriteAsync("uid=2000(shell)\n"u8.ToArray());
                                break;
                            }
                        }
                    }
                });
            }
        });

        await using var adbClient = new BoxPhone.Android.Adb.AdbSmartSocketClient(
            TestLoggerFactory.Create<BoxPhone.Android.Adb.AdbSmartSocketClient>(),
            "127.0.0.1",
            fakeAdbServer.Port);

        var coordinator = new PcUsbNetworkCoordinator(
            scopeFactory:             sp.GetRequiredService<IServiceScopeFactory>(),
            loggerFactory:            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch:               killSwitch,
            supervisor:               supervisor,
            log:                      TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false);

        bool tunnelOk = await coordinator.EnsureUsbCableTunnelAsync(adbClient, serial, CancellationToken.None);
        fakeAdbServer.Dispose();
        await adbServeTask;

        tunnelOk.Should().BeFalse(because: "Production must NOT fall back to VpnApkBootstrapper when RootTProxyBootstrapper fails");
        adbCommands.Should().NotContain(c => c.Contains("sockstun", StringComparison.OrdinalIgnoreCase),
            because: "sockstun.apk must never be pushed or started when AllowUnrootedVpnFallback is false");
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
    }
}
