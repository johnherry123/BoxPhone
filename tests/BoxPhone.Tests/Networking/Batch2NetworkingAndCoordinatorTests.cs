using System.Reflection;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.IpVerification;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Tunnel;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.StateMachine;
using BoxPhone.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BoxPhone.Tests.Networking;

public sealed class Batch2NetworkingAndCoordinatorTests
{
    private static async Task<Socket> CreateOneShotLoopbackServerAsync(string rawResponse)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        var server = await acceptTask;
        listener.Stop();

        _ = Task.Run(async () =>
        {
            using (server)
            {
                await using var stream = new NetworkStream(server, ownsSocket: false);
                byte[] buf = new byte[1024];
                _ = await stream.ReadAsync(buf);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(rawResponse));
                await stream.FlushAsync();
            }
        });
        return client;
    }

    [Fact]
    public void HardKillSwitch_TryRegisterAndBuildAndroidScript_EnforcesFailClosedAndBlocksIpv6()
    {
        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        const string serial = "KS-ATOMIC-01";
        ks.EnsureDeviceRegistered(serial);

        using var blockedSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        ks.TryRegister(serial, blockedSock).Should().BeFalse();

        ks.Release(serial);
        using var allowedSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        ks.TryRegister(serial, allowedSock).Should().BeTrue();
        ks.GetActiveConnectionCount(serial).Should().Be(1);

        ks.Engage(serial, KillReason.ManualOverride);
        ks.GetActiveConnectionCount(serial).Should().Be(0);

        string script = HardKillSwitch.BuildAndroidFilterFailClosedScript();
        script.Should().Contain("ip6tables -t filter");
        script.Should().Contain("BP_KS_V6");
    }

    [Fact]
    public async Task ExternalHttpProxy_RejectsFalse407Containing200AndCrLfInjection()
    {
        using var sock = await CreateOneShotLoopbackServerAsync(
            "HTTP/1.1 407 Proxy Auth Required (err 200)\r\nConnection: close\r\n\r\n");

        Func<Task> badStatus = async () =>
            await ExternalHttpProxy.HttpConnectHandshakeAsync(sock, "example.com", 443, null, null, CancellationToken.None);
        await badStatus.Should().ThrowAsync<SocketException>();

        using var dummySock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Func<Task> crlfInject = async () =>
            await ExternalHttpProxy.HttpConnectHandshakeAsync(dummySock, "example.com", 443, "user\r\nInjected: 1", "pw", CancellationToken.None);
        await crlfInject.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void AsnValidator_TimezoneCompatibility_RejectsOppositeOffsets_NoLevenshteinTrap()
    {
        var method = typeof(AsnValidator).GetMethod(
            "IsTimezoneCompatible",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        // Previously LevenshteinDistance("Etc/GMT+5", "Etc/GMT-5") == 1 falsely returned true!
        bool opposite = (bool)method.Invoke(null, ["Etc/GMT+5", "Etc/GMT-5"])!;
        opposite.Should().BeFalse();

        bool saigonAlias = (bool)method.Invoke(null, ["Asia/Saigon", "Asia/Ho_Chi_Minh"])!;
        saigonAlias.Should().BeTrue();
    }

    [Fact]
    public async Task ProxyTunnelBridge_PlainHttp_ForcesConnectionCloseAndRejectsOversizedHeaders()
    {
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        int upPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;

        string capturedUpstreamReq = string.Empty;
        var upTask = Task.Run(async () =>
        {
            using var s = await upstreamListener.AcceptSocketAsync();
            await using var ns = new NetworkStream(s, ownsSocket: false);
            byte[] buf = new byte[4096];
            int n = await ns.ReadAsync(buf);
            capturedUpstreamReq = Encoding.ASCII.GetString(buf, 0, n);
            await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK"));
        });

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        ks.EnsureDeviceRegistered("BRIDGE-HTTP-1");
        ks.Release("BRIDGE-HTTP-1");

        var upstream = Substitute.For<IUpstreamProxy>();
        upstream.Type.Returns(ProxyType.ExternalSocks5);
        upstream.ConnectUpstreamAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                sock.Connect(IPAddress.Loopback, upPort);
                return new ValueTask<Socket>(sock);
            });

        int bridgePort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            bridgePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        await using var bridge = new Socks5TunnelBridge(
            TestLoggerFactory.Create<Socks5TunnelBridge>(),
            upstream,
            ks,
            "BRIDGE-HTTP-1",
            bridgePort);
        await bridge.StartAsync();

        // 1. Plain HTTP forward proxy strips keep-alive and forces Connection: close
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, bridgePort);
            await using var cs = client.GetStream();
            byte[] req = Encoding.ASCII.GetBytes(
                $"GET http://127.0.0.1:{upPort}/hello HTTP/1.1\r\nHost: 127.0.0.1:{upPort}\r\nConnection: keep-alive\r\nProxy-Connection: keep-alive\r\n\r\n");
            await cs.WriteAsync(req);
            byte[] respBuf = new byte[512];
            int rn = await cs.ReadAsync(respBuf);
            Encoding.ASCII.GetString(respBuf, 0, rn).Should().Contain("200 OK");
        }
        await upTask;
        capturedUpstreamReq.Should().Contain("Connection: close");
        capturedUpstreamReq.Should().NotContain("keep-alive");

        // 2. Oversized incomplete header returns HTTP 431
        using (var client2 = new TcpClient())
        {
            await client2.ConnectAsync(IPAddress.Loopback, bridgePort);
            await using var cs2 = client2.GetStream();
            byte[] huge = Encoding.ASCII.GetBytes("GET http://example.com/ HTTP/1.1\r\n" + new string('X', 17_000));
            try { await cs2.WriteAsync(huge); } catch (IOException) { }
            byte[] respBuf = new byte[512];
            int rn = await cs2.ReadAsync(respBuf);
            Encoding.ASCII.GetString(respBuf, 0, rn).Should().Contain("431");
        }
    }

    [Fact]
    public async Task PcUsbNetworkCoordinator_ForceRotateThrow_RestoresActorAndFailsClosed()
    {
        const string serial = "NET-ROT-FAIL-01";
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
            db.ProxyProfiles.Add(new ProxyProfileEntity { Id = "p1", Name = "P1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801, RotationUrl = "http://127.0.0.1/rot" });
            db.Devices.Add(new DeviceEntity { Serial = serial, AssignedProxyId = "p1", TargetPackage = "com.shopee.vn", NetworkMode = "pc-proxy" });
            await db.SaveChangesAsync();
        }

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        actor.MarkBootstrapped();
        actor.Start();
        supervisor.Register(actor);

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask<IpRotationResult>>(_ => throw new HttpRequestException("Upstream reset endpoint died"));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var coord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var result = await coord.ApplyAndVerifyDeviceNetworkAsync(serial, forceRotate: true);
        result.Success.Should().BeFalse();
        ks.GetState(serial).Should().Be(KillSwitchState.Active);
        actor.State.Should().NotBe(DeviceLifecycleState.WaitingForIpRotation,
            because: "actor must not stay permanently stuck in WaitingForIpRotation on RotateIpAsync exception");
    }

    [Fact]
    public async Task PcUsbNetworkCoordinator_EmptyPcWanIp_FailsClosed()
    {
        const string serial = "NET-WAN-EMPTY-01";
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
            db.ProxyProfiles.Add(new ProxyProfileEntity { Id = "p2", Name = "P2", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10802 });
            db.Devices.Add(new DeviceEntity { Serial = serial, AssignedProxyId = "p2", NetworkMode = "pc-proxy" });
            await db.SaveChangesAsync();
        }

        string cleanJson = """
        { "status": "success", "countryCode": "VN", "timezone": "Asia/Ho_Chi_Minh", "isp": "Viettel", "org": "Viettel", "as": "AS7552 Viettel", "hosting": false, "proxy": false, "query": "171.224.10.10" }
        """;
        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateOneShotLoopbackServerAsync(
                $"HTTP/1.1 200 OK\r\nContent-Length: {Encoding.UTF8.GetByteCount(cleanJson)}\r\nConnection: close\r\n\r\n{cleanJson}")));
        proxy.ConnectUpstreamAsync("google.com", 443, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateOneShotLoopbackServerAsync(string.Empty)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());

        var coord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult(string.Empty));

        var result = await coord.ApplyAndVerifyDeviceNetworkAsync(serial);
        result.Success.Should().BeFalse();
        ks.GetState(serial).Should().Be(KillSwitchState.Active);
    }

    private static async Task<(
        SqliteConnection Sqlite,
        ServiceProvider Sp,
        HardKillSwitch KillSwitch,
        DeviceActorSupervisor Supervisor,
        PcUsbNetworkCoordinator Coordinator)> CreateCoordinatorWithIpApiAsync(
            string serial,
            string profileId,
            string ipApiJson,
            Func<string, string, CancellationToken, ValueTask<string>>? shellExec = null,
            Action<string, KillSwitchState>? killSwitchObserver = null)
    {
        var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id = profileId, Name = profileId, Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10802
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial = serial, AssignedProxyId = profileId, NetworkMode = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateOneShotLoopbackServerAsync(
                $"HTTP/1.1 200 OK\r\nContent-Length: {Encoding.UTF8.GetByteCount(ipApiJson)}\r\nConnection: close\r\n\r\n{ipApiJson}")));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var coord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: shellExec ?? ((_, _, _) => ValueTask.FromResult(string.Empty)),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"),
            killSwitchObserver: killSwitchObserver);

        return (sqlite, sp, ks, supervisor, coord);
    }

    [Theory]
    [InlineData("VN", true, "proxy=true")]
    [InlineData("SG", false, "không khớp vùng yêu cầu (VN)")]
    public async Task PcUsbNetworkCoordinator_RejectsFlaggedProxyAndForeignCountryIp(
        string countryCode, bool isProxy, string expectedMsgFragment)
    {
        string serial = $"NET-POLICY-{countryCode}-{(isProxy ? "PROXY" : "CLEAN")}";
        string json = $$"""
        { "status": "success", "countryCode": "{{countryCode}}", "timezone": "Asia/Ho_Chi_Minh", "isp": "Viettel", "org": "Viettel", "as": "AS7552 Viettel", "hosting": false, "proxy": {{(isProxy ? "true" : "false")}}, "query": "171.224.10.22" }
        """;

        var h = await CreateCoordinatorWithIpApiAsync(serial, "p-pol", json);
        await using var sqlite = h.Sqlite;
        await using var sp = h.Sp;
        await using var supervisor = h.Supervisor;

        var result = await h.Coordinator.ApplyAndVerifyDeviceNetworkAsync(serial);
        result.Success.Should().BeFalse();
        result.Message.Should().Contain(expectedMsgFragment);
        h.KillSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("", false)]
    public async Task PcUsbNetworkCoordinator_ReadsAllowUnsafePcDirectNetworkFromConfig(string value, bool expected)
    {
        var config = Substitute.For<Microsoft.Extensions.Configuration.IConfiguration>();

        // Every other key resolves to "missing" (null), so GetValue<T> falls back to its default.
        var emptySection = Substitute.For<Microsoft.Extensions.Configuration.IConfigurationSection>();
        emptySection.Value.Returns(_ => (string?)null);
        config.GetSection(Arg.Any<string>()).Returns(emptySection);

        var section = Substitute.For<Microsoft.Extensions.Configuration.IConfigurationSection>();
        string? sectionValue = string.IsNullOrEmpty(value) ? null : value;
        section.Value.Returns(_ => sectionValue);
        config.GetSection("BoxPhone:AllowUnsafePcDirectNetwork").Returns(section);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var coord = new PcUsbNetworkCoordinator(
            Substitute.For<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>()),
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            config);

        coord.AllowUnsafePcDirectNetwork.Should().Be(expected);
    }

    [Fact]
    public async Task PcUsbNetworkCoordinator_SyncsTimezoneAndLocale_BeforeKillSwitchRelease()
    {
        const string serial = "NET-TZ-BEFORE-REL-01";
        const string json = """
        { "status": "success", "countryCode": "VN", "timezone": "Asia/Ho_Chi_Minh", "isp": "Viettel", "org": "Viettel", "as": "AS7552 Viettel", "hosting": false, "proxy": false, "query": "171.224.10.33" }
        """;

        var events = new List<string>();
        var h = await CreateCoordinatorWithIpApiAsync(
            serial,
            "p-tz",
            json,
            shellExec: (_, cmd, _) =>
            {
                if (cmd.Contains("set-timezone", StringComparison.Ordinal))
                    events.Add($"Sync:{cmd}");
                return ValueTask.FromResult(string.Empty);
            },
            killSwitchObserver: (_, st) => events.Add($"KS:{st}"));
        await using var sqlite = h.Sqlite;
        await using var sp = h.Sp;
        await using var supervisor = h.Supervisor;

        var result = await h.Coordinator.ApplyAndVerifyDeviceNetworkAsync(serial);
        result.Success.Should().BeTrue();
        h.KillSwitch.GetState(serial).Should().Be(KillSwitchState.Released);

        int syncIdx = events.FindIndex(e =>
            e.StartsWith("Sync:", StringComparison.Ordinal) &&
            e.Contains("Asia/Ho_Chi_Minh", StringComparison.Ordinal) &&
            e.Contains("system_locales vi-VN", StringComparison.Ordinal));
        int releaseIdx = events.LastIndexOf("KS:Released");
        syncIdx.Should().BeGreaterThanOrEqualTo(0);
        releaseIdx.Should().BeGreaterThan(syncIdx);
    }
}
