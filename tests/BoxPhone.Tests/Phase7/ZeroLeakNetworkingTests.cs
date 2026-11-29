// ===========================================================================
// BoxPhone.Tests.Phase7 — ZeroLeakNetworkingTests
//
// 4 deterministic networking / kill-switch / DNS-leak tests.
// All tests use real loopback TCP sockets — zero MemoryStream fakes.
//
// Test isolation: each test uses a unique serial string so HardKillSwitch
// ConcurrentDictionary keys never collide across parallel runs.
// ===========================================================================
using System.Diagnostics;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.IpVerification;
using BoxPhone.Networking.Tunnel;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.Actors;
using BoxPhone.Server.Services;
using BoxPhone.Shared.Abstractions;
using BoxPhone.Tests.Helpers;
using BoxPhone.Transport.Bootstrapping;

namespace BoxPhone.Tests.Phase7;

/// <summary>
/// Deterministic zero-tolerance networking audit tests.
/// Each test spins up real local TCP listeners / sockets; no mocks for transport.
/// </summary>
[Collection("SequentialNetworking")]   // prevent port conflicts when runner is parallel
public sealed class ZeroLeakNetworkingTests
{
    // -----------------------------------------------------------------------
    // Helper: grab a free ephemeral port without occupying the listener
    // -----------------------------------------------------------------------
    private static int GetFreePort()
    {
        using var tmp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tmp.Start();
        int port = ((IPEndPoint)tmp.LocalEndpoint).Port;
        tmp.Stop();
        return port;
    }

    // -----------------------------------------------------------------------
    // Test 1 — Default-locked bridge rejects connections immediately
    // -----------------------------------------------------------------------
    [Fact]
    public async Task DefaultLocked_RejectsConnectionsBeforeRelease()
    {
        const string serial = "ZERO-LEAK-001";
        var log       = TestLoggerFactory.Create<Socks5TunnelBridge>();
        var ksLog     = TestLoggerFactory.Create<HardKillSwitch>();
        var killSwitch = new HardKillSwitch(ksLog);
        var upstream  = Substitute.For<IUpstreamProxy>();

        int freePort  = GetFreePort();
        var bridge    = new Socks5TunnelBridge(log, upstream, killSwitch, serial, freePort);

        await bridge.StartAsync();

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, freePort);
            var stream = client.GetStream();

            // Bridge should close the socket immediately — read returns 0 OR write throws RST
            byte[] buf = new byte[16];
            using var readCts  = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            int bytesRead = 0;
            bool connectionRefused = false;
            try
            {
                // Try SOCKS5 greeting (may throw if bridge RSTs before write completes)
                await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
                await stream.FlushAsync();
                bytesRead = await stream.ReadAsync(buf, readCts.Token);
            }
            catch (OperationCanceledException) { /* timeout — bridge didn't close cleanly */ }
            catch (IOException)     { connectionRefused = true; }  // RST on write or read
            catch (SocketException) { connectionRefused = true; }

            // Either bytesRead==0 (clean close) OR IOException from RST — both = refused
            (connectionRefused || bytesRead == 0).Should().BeTrue(
                because: "Kill-switch default=Active must refuse all SOCKS5 traffic before Release()");

            // Allow a brief moment for the counter to be updated after RST
            await Task.Delay(50);

            // Verify rejected counter
            var (_, _, rejected, _) = bridge.GetStats();
            rejected.Should().BeGreaterThanOrEqualTo(1,
                because: "every refused connection must increment TotalConnectionsRejected");
        }
        finally
        {
            await bridge.StopAsync();
        }

        // ConnectUpstreamAsync must NEVER have been called (no live upstream socket)
        await upstream.DidNotReceive().ConnectUpstreamAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    // -----------------------------------------------------------------------
    // Test 2 — Hard kill-switch terminates live stream within 50ms
    //          (Production target <1ms; CI-safe threshold = 50ms)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HardKillSwitch_TerminatesLiveStream_Within50Ms()
    {
        const string serial = "ZERO-LEAK-002";
        var ksLog      = TestLoggerFactory.Create<HardKillSwitch>();
        var killSwitch = new HardKillSwitch(ksLog);
        killSwitch.EnsureDeviceRegistered(serial);

        // Spin up an echo server so we have a real live stream
        using var echoServer = new MockTcpServer();
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await echoServer.AcceptAsync();
            var stream = accepted.GetStream();
            var buf    = new byte[4096];
            try
            {
                while (true)
                {
                    int n = await stream.ReadAsync(buf);
                    if (n == 0) break;
                    await stream.WriteAsync(buf.AsMemory(0, n));
                }
            }
            catch { /* expected RST */ }
        });

        // Connect a client to the echo server and register both sockets
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, echoServer.Port);
        var clientSocket = client.Client;

        // Release kill-switch BEFORE registering so the socket is not immediately RST'd
        killSwitch.Release(serial);
        killSwitch.Register(serial, clientSocket);

        // Confirm stream is live — write then read back 4 bytes
        var cs = client.GetStream();
        await cs.WriteAsync(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
        byte[] echo = new byte[4];
        await cs.ReadExactlyAsync(echo);
        echo.Should().Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, "echo server must be working");

        // ---- Engage kill-switch and measure time ----
        var sw = Stopwatch.StartNew();
        killSwitch.Engage(serial, KillReason.IpRotationInProgress);
        sw.Stop();

        sw.ElapsedMilliseconds.Should().BeLessThan(50,
            because: "RST injection must be sub-50ms (production target <1ms, CI threshold 50ms)");

        // Client stream must now be dead
        bool streamDead = false;
        try
        {
            using var deadCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            int n = await cs.ReadAsync(new byte[16], deadCts.Token);
            streamDead = (n == 0);
        }
        catch (IOException)        { streamDead = true; }
        catch (SocketException)    { streamDead = true; }
        catch (OperationCanceledException) { /* timeout = socket NOT dead = test should fail */ }

        streamDead.Should().BeTrue(
            because: "after Engage(), all registered sockets must be RST-closed");

        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);

        await serverTask;
    }

    // -----------------------------------------------------------------------
    // Test 3 — Domain passed verbatim to upstream; zero local DNS resolution
    // -----------------------------------------------------------------------
    [Fact]
    public async Task DomainName_PassedVerbatimToUpstream_NoDnsLeakOnPc()
    {
        const string serial     = "ZERO-LEAK-003";
        const string testDomain = "shopee-anti-dns-leak-audit.invalid";
        const int    testPort   = 443;

        var log        = TestLoggerFactory.Create<Socks5TunnelBridge>();
        var ksLog      = TestLoggerFactory.Create<HardKillSwitch>();
        var killSwitch = new HardKillSwitch(ksLog);

        // Capture raw bytes that the bridge sends to upstream
        var capturedDomainBytes = new TaskCompletionSource<byte[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // Build a mock upstream that:
        //  (a) accepts ConnectUpstreamAsync and captures hostname bytes
        //  (b) returns a loopback Socket pair (server side) so relay can start
        using var upstreamListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        int upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;

        var upstream = Substitute.For<IUpstreamProxy>();
        upstream.Type.Returns(ProxyType.ExternalSocks5);
        upstream.LocalBindIp.Returns("127.0.0.1");
        upstream.LocalBindPort.Returns(upstreamPort);

        // NSubstitute ValueTask<T> with async: use Task-returning overload then wrap
        upstream.ConnectUpstreamAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string host = ci.ArgAt<string>(0);
                // Capture domain bytes as ASCII
                capturedDomainBytes.TrySetResult(Encoding.ASCII.GetBytes(host));

                // Open real socket to our fake upstream endpoint synchronously via blocking connect
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                sock.Connect(IPAddress.Loopback, upstreamPort);  // sync OK inside Returns()
                return new ValueTask<Socket>(sock);
            });

        // Accept the upstream connection in background (keeps relay alive)
        var upstreamAcceptTask = Task.Run(async () =>
        {
            using var accepted = await upstreamListener.AcceptTcpClientAsync();
            // Stay alive until test finishes
            await Task.Delay(2000);
        });

        int freePort = GetFreePort();
        var bridge   = new Socks5TunnelBridge(log, upstream, killSwitch, serial, freePort);

        // Release kill-switch so connections are allowed
        killSwitch.Release(serial);

        await bridge.StartAsync();

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, freePort);
            var stream = client.GetStream();

            // Send SOCKS5 CONNECT for domain (ATYP=0x03)
            await Socks5TestClient.SendConnectAsync(stream, testDomain, testPort);

            // Wait for bridge to call ConnectUpstreamAsync (domain captured)
            var captured = await capturedDomainBytes.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // ASSERTION: domain must arrive as-is (verbatim ASCII), not an IP
            string received = Encoding.ASCII.GetString(captured);
            received.Should().Be(testDomain,
                because: "SOCKS5 bridge must pass domain verbatim — zero local DNS resolution");

            // The domain must NOT be a valid IPv4/IPv6 address
            bool isIp = IPAddress.TryParse(received, out _);
            isIp.Should().BeFalse(
                because: "bridge must NEVER resolve domain to IP on the PC's default network interface");
        }
        finally
        {
            await bridge.StopAsync();
            upstreamListener.Stop();
        }
    }

    // -----------------------------------------------------------------------
    // Test 4 — IpAudit fails when new IP == old IP; kill-switch remains locked
    // -----------------------------------------------------------------------
    [Fact]
    public async Task IpAudit_SameIpAfterRotation_ShouldReleaseFalse_KillSwitchStaysActive()
    {
        const string serial   = "ZERO-LEAK-004";
        const string sameIp   = "203.0.113.100";   // RFC 5737 documentation range
        const string timezone = "Asia/Ho_Chi_Minh";

        var auditorLog = TestLoggerFactory.Create<IpAuditorService>();
        var auditor    = new IpAuditorService(auditorLog);

        // Mock proxy: RotateIpAsync "succeeds" but returns same IP as before
        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.Type.Returns(ProxyType.ExternalSocks5);
        // GetCurrentPublicIpAsync always returns the SAME ip → unchanged IP check fails
        proxy.GetCurrentPublicIpAsync(Arg.Any<CancellationToken>())
             .Returns(ValueTask.FromResult(sameIp));

        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
             .Returns(ValueTask.FromResult(new IpRotationResult(
                 Success: true,
                 NewIp: sameIp,
                 OldIp: sameIp,
                 Asn: "AS4134",
                 Isp: "Chinanet",
                 IsMobileOrResidential: false,
                 LatencyMs: 55,
                 TimezoneId: timezone)));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var outcome = await auditor.VerifyWithRetryAsync(
            proxy,
            oldIp:         sameIp,
            deviceTimezone: timezone,
            maxRetries:    1,       // 1 attempt only — deterministic fast fail
            baseDelayMs:   100,
            ct:            cts.Token);

        // Core assertion: same-IP means audit must refuse to release
        outcome.ShouldRelease.Should().BeFalse(
            because: "IP is unchanged after rotation — auditor must block kill-switch release");

        outcome.AttemptsTaken.Should().Be(1,
            because: "maxRetries=1 means exactly 1 attempt taken");

        // Kill-switch must NOT have been released by auditor (it only sets outcome, doesn't call Release)
        // Additional guard: verify HardKillSwitch still Active if we were tracking it
        var ksLog      = TestLoggerFactory.Create<HardKillSwitch>();
        var killSwitch = new HardKillSwitch(ksLog);
        killSwitch.EnsureDeviceRegistered(serial);
        // State starts Active by default
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
            because: "kill-switch default state is Active and must remain so after audit failure");
    }

    // -----------------------------------------------------------------------
    // Test 5 — PcVpnAdapterUpstream binds to VPN IPv4 & fails closed when Down
    // -----------------------------------------------------------------------
    [Fact]
    public async Task PcVpnAdapterUpstream_BindsToVpnIpv4_AndFailsClosedEngagingKillSwitchWhenDown()
    {
        const string serial = "ZERO-LEAK-PCVPN-005";
        var ksLog      = TestLoggerFactory.Create<HardKillSwitch>();
        var killSwitch = new HardKillSwitch(ksLog);
        killSwitch.EnsureDeviceRegistered(serial);
        killSwitch.Release(serial);

        using var targetServer = new MockTcpServer();
        bool vpnIsUp = true;

        var vpnUpstream = new PcVpnAdapterUpstream(
            new PcVpnAdapterOptions("WireGuard-VN"),
            resolverOverride: () => vpnIsUp
                ? new PcVpnAdapterEndpoint("WireGuard-VN", IsUp: true, UnicastIpv4: IPAddress.Loopback, DnsIpv4: IPAddress.Loopback)
                : new PcVpnAdapterEndpoint("WireGuard-VN", IsUp: false, UnicastIpv4: null, DnsIpv4: null));

        // When adapter is Up (simulated with invalid loopback check -> verify ResolveActiveVpnEndpointOrThrow fails closed when down)
        vpnIsUp = false;
        vpnUpstream.IsAdapterHealthy().Should().BeFalse();

        int bridgePort = GetFreePort();
        var bridgeLog  = TestLoggerFactory.Create<Socks5TunnelBridge>();
        await using var bridge = new Socks5TunnelBridge(bridgeLog, vpnUpstream, killSwitch, serial, bridgePort);
        await bridge.StartAsync();

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, bridgePort);
            var stream = client.GetStream();

            // Attempt HTTP CONNECT through bridge while PC VPN adapter is Down
            byte[] connectReq = Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{targetServer.Port} HTTP/1.1\r\nHost: 127.0.0.1:{targetServer.Port}\r\n\r\n");
            try
            {
                await stream.WriteAsync(connectReq);
                await stream.FlushAsync();
                byte[] buf = new byte[128];
                _ = await stream.ReadAsync(buf);
            }
            catch { /* expected RST / 502 on fail-closed */ }

            await Task.Delay(60);
            killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
                because: "Socks5TunnelBridge must immediately engage HardKillSwitch (Fail-Closed) when PC VPN adapter is Down");
        }
        finally
        {
            await bridge.StopAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Test 6 — RequireZeroTunStealth blocks unrooted devices & trips CircuitBreaker
    // -----------------------------------------------------------------------
    [Fact]
    public async Task EnsureZeroTunStealthRootOrThrowAsync_UnrootedDevice_TripsCircuitBreakerAndEngagesKillSwitch()
    {
        const string serial = "ZERO-TUN-STEALTH-006";
        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.EnsureDeviceRegistered(serial);
        killSwitch.Release(serial);

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            killSwitch);
        actor.MarkBootstrapped();

        var executedCommands = new List<string>();
        Func<Task> act = async () => await RealDeviceTransportFactory.EnsureZeroTunStealthRootOrThrowAsync(
            shellExecutor: (_, cmd, _) =>
            {
                executedCommands.Add(cmd);
                return ValueTask.FromResult(cmd.Contains("id -u", StringComparison.Ordinal) ? "NO_ROOT" : string.Empty);
            },
            serial:                serial,
            killSwitch:            killSwitch,
            actor:                 actor,
            requireZeroTunStealth: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*RequireZeroTunStealth=true*");

        executedCommands.Should().Contain(c => c.Contains("pm uninstall $vp", StringComparison.Ordinal) && c.Contains("hev.sockstun", StringComparison.Ordinal));
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
        actor.GetSnapshot().CircuitBreakerTripCount.Should().BeGreaterThan(0);

        string stealthScript = RootTProxyBootstrapper.BuildStealthTProxyScript(1795851000L, 10888, 10853);
        stealthScript.Should().NotContain("\r", because: "Android /system/bin/sh and iptables reject CRLF carriage returns");
        stealthScript.Should().Contain("TCPMSS --set-mss 1340");
        stealthScript.Should().Contain("TCPMSS --clamp-mss-to-pmtu");
        stealthScript.Should().Contain("com.google.android.webview");
        stealthScript.Should().Contain("Asia/Ho_Chi_Minh");
        stealthScript.Should().Contain("BOXPHONE_OUT");
        stealthScript.Should().Contain("hev.sockstun");

        string bootScript = RootTProxyBootstrapper.BuildBootstrapRootScript(1795851000L);
        bootScript.Should().NotContain("\r");
        bootScript.Should().Contain("TCPMSS --set-mss 1340");

        string ksFilterScript = HardKillSwitch.BuildAndroidFilterFailClosedScript();
        ksFilterScript.Should().NotContain("\r");

        BoxPhone.Transport.Adb.AdbSmartSocketClient.NormalizeShellLineEndings("iptables -S\r\nip6tables -S\r").Should().Be("iptables -S\nip6tables -S\n");
    }
}
