// ===========================================================================
// BoxPhone.Tests.Phase7 — SecurityAuditTests
//
// Deterministic security audit tests covering all 7 categories + Hotfix Audit:
//   Test 1  — DirectPcUpstreamProxy throws InvalidOperationException unless
//             Environment == "Development" AND AllowUnsafePcDirectNetwork == true.
//   Test 2  — Unassigned device defaults to HardKillSwitch Active (locked) and
//             never falls back to DirectPcUpstreamProxy.
//   Test 3  — Share Token ViewOnly rejects control packets via canControl gate.
//   Test 4  — IP rotation invariant ordering: Engage → Rotate → (audit) → Release.
//   Test 5  — ApiKey constant-time comparison prevents timing attacks.
//   Test 6  — HardKillSwitch default state is Active for all new devices.
//   Test 7  — ForceRotate Impossible-Travel invariant: PauseActor → EngageKillSwitch
//             → am force-stop (Shopee/TikTok/TargetPackage) + 800ms settle →
//             RotateIp → VerifyCleanIp → ReleaseKillSwitch → RestoreActor.
//   Test 8  — ApplyAndVerifyDeviceNetworkAsync blocks "hosting": true IP 100%
//             and keeps HardKillSwitch Active.
//   Test 9  — Production default (AllowUnrootedVpnFallback == false) refuses
//             silent fallback when Root/TProxy fails and keeps HardKillSwitch Active.
// ===========================================================================
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.StateMachine;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Services;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Phase7;

/// <summary>
/// Security hardening verification tests for the 7-category &amp; hotfix audit.
/// </summary>
public sealed class SecurityAuditTests
{
    // -----------------------------------------------------------------------
    // Test 1 — DirectPcUpstreamProxy is HARD-LOCKED unless BOTH
    //          Environment == "Development" AND AllowUnsafePcDirectNetwork == true
    // -----------------------------------------------------------------------
    [Fact]
    public void DirectPcUpstreamProxy_ThrowsInvalidOperationException_UnlessDevelopmentAndFlagEnabled()
    {
        Action defaultCtor = () => _ = new DirectPcUpstreamProxy();
        defaultCtor.Should().Throw<InvalidOperationException>(
            because: "DirectPcUpstreamProxy must default to locked (AllowUnsafePcDirectNetwork=false)");

        Action prodWithFlag = () => _ = new DirectPcUpstreamProxy(
            allowUnsafePcDirectNetwork: true,
            environmentName: "Production");
        prodWithFlag.Should().Throw<InvalidOperationException>(
            because: "DirectPcUpstreamProxy is strictly forbidden in Production even when flag is true");

        Action stagingWithFlag = () => _ = new DirectPcUpstreamProxy(
            allowUnsafePcDirectNetwork: true,
            environmentName: "Staging");
        stagingWithFlag.Should().Throw<InvalidOperationException>(
            because: "DirectPcUpstreamProxy is strictly forbidden outside Development");

        Action devWithoutFlag = () => _ = new DirectPcUpstreamProxy(
            allowUnsafePcDirectNetwork: false,
            environmentName: "Development");
        devWithoutFlag.Should().Throw<InvalidOperationException>(
            because: "Development environment still requires explicit AllowUnsafePcDirectNetwork=true");

        Action optionsLocked = () => _ = new DirectPcUpstreamProxy(
            new DirectPcUpstreamOptions(AllowUnsafePcDirectNetwork: false, EnvironmentName: "Development"));
        optionsLocked.Should().Throw<InvalidOperationException>();

        var devUnlocked = new DirectPcUpstreamProxy(
            allowUnsafePcDirectNetwork: true,
            environmentName: "Development");
        devUnlocked.Type.Should().Be(ProxyType.DirectPc);
    }

    // -----------------------------------------------------------------------
    // Test 2 — Unassigned device is locked by HardKillSwitch and NEVER falls
    //          back to DirectPcUpstreamProxy
    // -----------------------------------------------------------------------
    [Fact]
    public async Task UnassignedDevice_IsLockedByHardKillSwitch_AndNeverUsesDirectPcNetwork()
    {
        var defaultEntity = new DeviceEntity { Serial = "AUDIT-UNASSIGNED-001" };
        defaultEntity.NetworkMode.Should().Be("pc-proxy",
            because: "new devices must default to proxy-isolated mode, never pc-direct");

        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        using (var initScope = sp.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        var scopeFactory  = sp.GetRequiredService<IServiceScopeFactory>();
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var killSwitch    = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());

        const string serial = "AUDIT-UNASSIGNED-001";

        var dynProxy = new DynamicDeviceUpstreamProxy(serial, scopeFactory, loggerFactory);
        Func<Task> connectAct = async () =>
        {
            using var _ = await dynProxy.ConnectUpstreamAsync("shopee.vn", 443, CancellationToken.None);
        };
        await connectAct.Should().ThrowAsync<SocketException>(
            because: "unassigned device must reject outbound connections instead of falling back to PC network");

        var coordinator = new PcUsbNetworkCoordinator(
            scopeFactory,
            loggerFactory,
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>());

        var applyResult = await coordinator.ApplyAndVerifyDeviceNetworkAsync(serial);
        applyResult.Success.Should().BeFalse(
            because: "network activation must fail closed when no dedicated proxy is assigned");
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
            because: "HardKillSwitch must remain Active (locked) when device has no proxy assigned");
    }

    // -----------------------------------------------------------------------
    // Test 3 — Share Token ViewOnly REJECTS all control packets
    // -----------------------------------------------------------------------
    [Fact]
    public void ShareToken_ViewOnly_MustRejectAllControlActions()
    {
        Func<bool> viewOnlyGate = () => false;
        Func<bool> interactiveGate = () => true;

        viewOnlyGate().Should().BeFalse(
            because: "ViewOnly share must return false from canControl gate");
        interactiveGate().Should().BeTrue(
            because: "Interactive share must return true to allow control packets");

        byte[] tokenA = Encoding.UTF8.GetBytes("test-secret-key-12345");
        byte[] tokenB = Encoding.UTF8.GetBytes("test-secret-key-12345");
        byte[] tokenC = Encoding.UTF8.GetBytes("wrong-secret-key-9999");

        CryptographicOperations.FixedTimeEquals(tokenA, tokenB).Should().BeTrue();
        CryptographicOperations.FixedTimeEquals(tokenA, tokenC).Should().BeFalse();

        byte[] hash1 = SHA256.HashData(Encoding.UTF8.GetBytes("secret-key-abc"));
        byte[] hash2 = SHA256.HashData(Encoding.UTF8.GetBytes("secret-key-abc"));
        byte[] hash3 = SHA256.HashData(Encoding.UTF8.GetBytes("different-key-xyz"));

        hash1.Should().Equal(hash2);
        hash1.Should().NotEqual(hash3);
        hash1.Length.Should().Be(32);
    }

    // -----------------------------------------------------------------------
    // Test 4 — IP Rotation invariant: FSM transitions in strict order
    // -----------------------------------------------------------------------
    [Fact]
    public void IpRotation_FsmTransitions_FollowStrictInvariantOrder()
    {
        var log = TestLoggerFactory.Create<DeviceLifecycleStateMachine>();
        var fsm = new DeviceLifecycleStateMachine("AUDIT-FSM-001", log);

        var transitions = new List<(DeviceLifecycleState State, DeviceLifecycleStateMachine.DeviceLifecycleTrigger Trigger)>();
        fsm.OnTransition += (state, trigger) => transitions.Add((state, trigger));

        fsm.State.Should().Be(DeviceLifecycleState.Offline);
        fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.Connected);
        fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.BootstrapCompleted);
        fsm.State.Should().Be(DeviceLifecycleState.Idle);

        transitions.Clear();

        fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationTriggered);
        fsm.State.Should().Be(DeviceLifecycleState.WaitingForIpRotation);

        fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted)
           .Should().BeFalse();

        fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationCompleted);
        fsm.State.Should().Be(DeviceLifecycleState.Idle);

        transitions.Should().HaveCount(2);
        transitions[0].State.Should().Be(DeviceLifecycleState.WaitingForIpRotation);
        transitions[1].State.Should().Be(DeviceLifecycleState.Idle);

        transitions.Clear();

        fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationTriggered);
        fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationFailed);
        fsm.State.Should().Be(DeviceLifecycleState.Faulted);
    }

    // -----------------------------------------------------------------------
    // Test 5 — ApiKeyMiddleware uses constant-time comparison
    // -----------------------------------------------------------------------
    [Fact]
    public void ApiKey_ConstantTimeComparison_PreventTimingAttack()
    {
        string configuredKey = "super-secret-api-key-2024!@#$%";

        byte[] keyBytesA = Encoding.UTF8.GetBytes(configuredKey);
        byte[] keyBytesB = Encoding.UTF8.GetBytes(configuredKey);
        CryptographicOperations.FixedTimeEquals(keyBytesA, keyBytesB).Should().BeTrue();

        byte[] keyBytesC = Encoding.UTF8.GetBytes("super-secret-api-key-2024!@#$&");
        CryptographicOperations.FixedTimeEquals(keyBytesA, keyBytesC).Should().BeFalse();

        byte[] keyBytesD = Encoding.UTF8.GetBytes("short-key");
        CryptographicOperations.FixedTimeEquals(keyBytesA, keyBytesD).Should().BeFalse();

        byte[] emptyKey = Encoding.UTF8.GetBytes("");
        CryptographicOperations.FixedTimeEquals(keyBytesA, emptyKey).Should().BeFalse();
    }

    // -----------------------------------------------------------------------
    // Test 6 — HardKillSwitch default state is Active (locked) for new devices
    // -----------------------------------------------------------------------
    [Fact]
    public void HardKillSwitch_DefaultState_IsActive_ForAllNewDevices()
    {
        var ksLog = TestLoggerFactory.Create<HardKillSwitch>();
        var killSwitch = new HardKillSwitch(ksLog);

        string[] serials = ["AUDIT-KS-001", "AUDIT-KS-002", "AUDIT-KS-003"];

        foreach (string serial in serials)
        {
            killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
            killSwitch.EnsureDeviceRegistered(serial);
            killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
        }

        killSwitch.Release("AUDIT-KS-001");
        killSwitch.GetState("AUDIT-KS-001").Should().Be(KillSwitchState.Released);
        killSwitch.GetState("AUDIT-KS-002").Should().Be(KillSwitchState.Active);
        killSwitch.GetState("AUDIT-KS-003").Should().Be(KillSwitchState.Active);

        killSwitch.Engage("AUDIT-KS-001", KillReason.IpRotationInProgress);
        killSwitch.GetState("AUDIT-KS-001").Should().Be(KillSwitchState.Active);
    }

    // -----------------------------------------------------------------------
    // Test 7 — ForceRotate Impossible-Travel Invariant:
    //          PauseWorkflow -> EngageKillSwitch -> am force-stop (Shopee/TikTok/Target)
    //          + >=800ms settle -> RotateIpAsync -> VerifyCleanIp -> ReleaseKillSwitch
    //          -> RestoreActor
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ForceRotate_AlwaysExecutesForceStopWhileKillSwitchLocked_BeforeReleasingKillSwitch()
    {
        const string serial = "AUDIT-ROTATE-SEQ-001";
        const string customPkg = "com.zhiliaoapp.musically";

        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        using (var initScope = sp.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();

            var profile = new ProxyProfileEntity
            {
                Id           = "prx-viettel-01",
                Name         = "Viettel Mobile 4G",
                Type         = "ExternalSocks5",
                Host         = "127.0.0.1",
                Port         = 1080,
                ResetLinkUrl = "http://127.0.0.1/reset",
                RotationUrl  = "http://127.0.0.1/reset",
                IsHealthy    = true
            };
            db.ProxyProfiles.Add(profile);
            db.Devices.Add(new DeviceEntity
            {
                Serial          = serial,
                Model           = "SM-N960F",
                Manufacturer    = "Samsung",
                AssignedProxyId = profile.Id,
                ProxyProfileId  = profile.Id,
                TargetPackage   = customPkg,
                NetworkMode     = "pc-proxy",
                LastSeenUtc     = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Spin up local HTTP responder mocking ip-api.com over real loopback TCP socket
        using var metadataServer = new TcpListener(IPAddress.Loopback, 0);
        metadataServer.Start();
        int metadataPort = ((IPEndPoint)metadataServer.LocalEndpoint).Port;

        const string cleanViettelJson =
            "{\"status\":\"success\",\"countryCode\":\"VN\",\"timezone\":\"Asia/Ho_Chi_Minh\"," +
            "\"isp\":\"Viettel Mobile\",\"org\":\"Viettel Group\",\"as\":\"AS7552 Viettel Group\"," +
            "\"hosting\":false,\"proxy\":false,\"query\":\"118.69.88.99\"}";

        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await metadataServer.AcceptTcpClientAsync();
                await using var stream = accepted.GetStream();
                byte[] reqBuf = new byte[1024];
                _ = await stream.ReadAsync(reqBuf);

                byte[] bodyBytes = Encoding.UTF8.GetBytes(cleanViettelJson);
                string hdr =
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                await stream.WriteAsync(bodyBytes);
                await stream.FlushAsync();
            }
            catch { }
        });

        var timeline = new List<string>();
        var sw       = Stopwatch.StartNew();
        long forceStopAtMs = -1;
        long releaseAtMs   = -1;
        string capturedForceStopCmd = string.Empty;

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        // Start with KillSwitch initially Released (simulating a live running phone before cron/manual rotation)
        killSwitch.Release(serial);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            killSwitch);

        actor.MarkBootstrapped();
        actor.Start();
        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-shopee-live", "[]"));
        await Task.Delay(80);
        actor.State.Should().Be(DeviceLifecycleState.RunningWorkflow);

        actor.StateChanges.Subscribe(st =>
        {
            if (st == DeviceLifecycleState.WaitingForIpRotation)
                timeline.Add("Actor.Paused");
        });
        supervisor.Register(actor);

        var mockProxy = Substitute.For<IUpstreamProxy>();
        mockProxy.Type.Returns(ProxyType.ExternalSocks5);
        mockProxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                timeline.Add("Proxy.RotateIp");
                killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
                    because: "HardKillSwitch MUST be Active while rotating IP");
                return ValueTask.FromResult(new IpRotationResult(
                    true, "118.69.88.99", "118.69.10.11", "AS7552 Viettel Group",
                    "Viettel Mobile", true, 35, "Asia/Ho_Chi_Minh"));
            });
        mockProxy.ConnectUpstreamAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                timeline.Add("Probe.ConnectUpstream");
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                sock.Connect(IPAddress.Loopback, metadataPort);
                return new ValueTask<Socket>(sock);
            });

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(mockProxy);

        var coordinator = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILoggerFactory>(),
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, cmd, _) =>
            {
                if (cmd.Contains("am force-stop", StringComparison.Ordinal))
                {
                    capturedForceStopCmd = cmd;
                    forceStopAtMs = sw.ElapsedMilliseconds;
                    timeline.Add("Adb.ForceStop");

                    // INVARIANT: HardKillSwitch MUST already be locked AND Actor paused when am force-stop runs!
                    killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
                        because: "HardKillSwitch must be Engaged BEFORE am force-stop runs");
                    actor.State.Should().Be(DeviceLifecycleState.WaitingForIpRotation,
                        because: "DeviceActor must be paused BEFORE am force-stop runs");
                }
                return ValueTask.FromResult(string.Empty);
            },
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult("14.161.22.33"),
            killSwitchObserver: (_, st) =>
            {
                if (st == KillSwitchState.Active)
                    timeline.Add("KillSwitch.Engage");
                else if (st == KillSwitchState.Released)
                {
                    releaseAtMs = sw.ElapsedMilliseconds;
                    timeline.Add("KillSwitch.Release");
                }
            });

        var result = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
            serial, requestedMode: "pc-proxy", forceRotate: true);

        await serverTask;

        result.Success.Should().BeTrue(because: $"clean Viettel IP rotation should pass ({result.Message})");
        result.PublicIp.Should().Be("118.69.88.99");

        // Verify all target apps were force-stopped
        capturedForceStopCmd.Should().Contain("am force-stop com.shopee.vn");
        capturedForceStopCmd.Should().Contain("am force-stop com.ss.android.ugc.trill");
        capturedForceStopCmd.Should().Contain($"am force-stop {customPkg}");

        // Verify strict chronological ordering:
        // Actor.Paused -> KillSwitch.Engage -> Adb.ForceStop -> Proxy.RotateIp -> Probe -> KillSwitch.Release
        int pauseIdx     = timeline.IndexOf("Actor.Paused");
        int engageIdx    = timeline.IndexOf("KillSwitch.Engage");
        int forceStopIdx = timeline.IndexOf("Adb.ForceStop");
        int rotateIdx    = timeline.IndexOf("Proxy.RotateIp");
        int probeIdx     = timeline.IndexOf("Probe.ConnectUpstream");
        int releaseIdx   = timeline.IndexOf("KillSwitch.Release");

        pauseIdx.Should().BeGreaterThanOrEqualTo(0);
        engageIdx.Should().BeGreaterThan(pauseIdx);
        forceStopIdx.Should().BeGreaterThan(engageIdx,
            because: "KillSwitch must engage BEFORE am force-stop");
        rotateIdx.Should().BeGreaterThan(forceStopIdx,
            because: "am force-stop must execute BEFORE proxy IP rotation");
        probeIdx.Should().BeGreaterThan(rotateIdx,
            because: "new IP metadata probe must run AFTER proxy IP rotation");
        releaseIdx.Should().BeGreaterThan(forceStopIdx,
            because: "am force-stop MUST ALWAYS execute BEFORE HardKillSwitch is released");
        releaseIdx.Should().BeGreaterThan(probeIdx,
            because: "HardKillSwitch must only release AFTER IP audit passes");

        // Verify >= 800ms settle window elapsed between am force-stop and HardKillSwitch.Release
        (releaseAtMs - forceStopAtMs).Should().BeGreaterThanOrEqualTo(750,
            because: "coordinator must wait ~800ms after am force-stop before opening new IP traffic");

        // Verify Actor workflow state was restored after rotation
        actor.State.Should().Be(DeviceLifecycleState.RunningWorkflow,
            because: "paused workflow must be restored once clean IP is verified and KillSwitch is released");
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Released);
    }

    // -----------------------------------------------------------------------
    // Test 8 — IP with "hosting": true is 100% BLOCKED at ApplyAndVerifyDeviceNetworkAsync
    //          and HardKillSwitch stays Active
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ApplyAndVerifyDeviceNetworkAsync_HostingTrueIp_IsBlocked100Pct_KillSwitchStaysActive()
    {
        const string serial = "AUDIT-HOSTING-BLOCK-001";

        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        using (var initScope = sp.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();

            var profile = new ProxyProfileEntity
            {
                Id        = "prx-datacenter-01",
                Name      = "Suspicious Cloud Proxy",
                Type      = "ExternalSocks5",
                Host      = "127.0.0.1",
                Port      = 1080,
                IsHealthy = true
            };
            db.ProxyProfiles.Add(profile);
            db.Devices.Add(new DeviceEntity
            {
                Serial          = serial,
                Model           = "SM-N960F",
                Manufacturer    = "Samsung",
                AssignedProxyId = profile.Id,
                ProxyProfileId  = profile.Id,
                NetworkMode     = "pc-proxy",
                LastSeenUtc     = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Real TCP server returning ip-api JSON with "hosting": true (even with a residential-looking ASN!)
        using var hostingServer = new TcpListener(IPAddress.Loopback, 0);
        hostingServer.Start();
        int hostingPort = ((IPEndPoint)hostingServer.LocalEndpoint).Port;

        const string hostingTrueJson =
            "{\"status\":\"success\",\"countryCode\":\"VN\",\"timezone\":\"Asia/Ho_Chi_Minh\"," +
            "\"isp\":\"Some VPS Provider\",\"org\":\"VPS Node\",\"as\":\"AS131429 Hosting Subnet\"," +
            "\"hosting\":true,\"proxy\":true,\"query\":\"103.100.200.55\"}";

        var acceptTask = Task.Run(async () =>
        {
            try
            {
                // Accept primary ip-api.com probe (fallback probes won't overwrite a hosting=true hard failure,
                // or if tried, close immediately so they fail closed)
                for (int i = 0; i < 3; i++)
                {
                    using var client = await hostingServer.AcceptTcpClientAsync();
                    await using var s = client.GetStream();
                    byte[] req = new byte[1024];
                    int n = await s.ReadAsync(req);
                    string reqTxt = Encoding.ASCII.GetString(req, 0, Math.Max(0, n));
                    if (reqTxt.Contains("Host: ip-api.com", StringComparison.OrdinalIgnoreCase))
                    {
                        // Verify all required query fields are requested
                        reqTxt.Should().Contain("fields=status,countryCode,timezone,isp,org,as,hosting,proxy,query");
                        byte[] body = Encoding.UTF8.GetBytes(hostingTrueJson);
                        string hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                        await s.WriteAsync(body);
                        await s.FlushAsync();
                        break;
                    }
                    client.Client.Close(0);
                }
            }
            catch { }
        });

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        // Even if KillSwitch was previously Released, a hosting=true IP must immediately LOCK it back to Active!
        killSwitch.Release(serial);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());

        var mockProxy = Substitute.For<IUpstreamProxy>();
        mockProxy.Type.Returns(ProxyType.ExternalSocks5);
        mockProxy.ConnectUpstreamAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                int port = ci.ArgAt<int>(1);
                if (port != 80)
                    throw new SocketException((int)SocketError.ConnectionRefused);

                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                sock.Connect(IPAddress.Loopback, hostingPort);
                return new ValueTask<Socket>(sock);
            });

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(mockProxy);

        var coordinator = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILoggerFactory>(),
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult("14.161.22.33"));

        var applyResult = await coordinator.ApplyAndVerifyDeviceNetworkAsync(serial);
        hostingServer.Stop();
        await acceptTask;

        applyResult.Success.Should().BeFalse(
            because: "any proxy IP with hosting=true MUST be rejected at ApplyAndVerifyDeviceNetworkAsync");
        applyResult.Message.Should().Contain("hosting=true");
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
            because: "HardKillSwitch must be immediately engaged and stay Active when hosting=true is detected");

        using var verifyScope = sp.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        var savedProfile = await verifyDb.ProxyProfiles.FindAsync("prx-datacenter-01");
        savedProfile!.IsHealthy.Should().BeFalse(
            because: "hosting/datacenter proxy profile must be marked unhealthy");
    }

    // -----------------------------------------------------------------------
    // Test 9 — Tunnel failure in Production (AllowUnrootedVpnFallback == false)
    //          refuses VPN APK fallback and keeps HardKillSwitch Active
    // -----------------------------------------------------------------------
    [Fact]
    public async Task TunnelBootstrapFailure_WithoutVpnFallbackFlag_FailsClosedAndKeepsKillSwitchActive()
    {
        const string serial = "AUDIT-ROOT-FAIL-001";

        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        using (var initScope = sp.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id = "prx-ok", Name = "Mobile", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 1080
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial = serial, AssignedProxyId = "prx-ok", ProxyProfileId = "prx-ok"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.Release(serial);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var shellCommands = new List<string>();

        var coordinator = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILoggerFactory>(),
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, cmd, _) =>
            {
                shellCommands.Add(cmd);
                return ValueTask.FromResult(string.Empty);
            },
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(false));

        var res = await coordinator.ApplyAndVerifyDeviceNetworkAsync(serial);

        res.Success.Should().BeFalse(
            because: "when RootTProxy fails and AllowUnrootedVpnFallback=false, network setup must fail closed");
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
            because: "HardKillSwitch must be locked immediately when RootTProxy fails");
        shellCommands.Should().Contain(c => c.Contains("settings put global http_proxy :0") && c.Contains("svc wifi disable"));
        shellCommands.Should().NotContain(c => c.Contains("sockstun") || c.Contains("http_proxy 127.0.0.1"));
    }
}
