// ===========================================================================
// BoxPhone.Tests.SessionReset — SessionResetPipelineTests
//
// Acceptance test suite for Part 3 — 6-Step DeviceSessionResetOrchestrator:
//   1. Invariant step order 1 -> 2 -> 3 -> 4 -> 5 -> 6, HardKillSwitch held
//      strictly Active from Step 1 through the end of Step 4 (only released in
//      Step 5), Play Store installer flag (-i "com.android.vending") in Step 4,
//      and transition to DeviceLifecycleState.Ready + SessionResetAuditEntity in Step 6.
//   2. Step 2 failure (unchanged IP or hosting=true) blocks transition to Ready,
//      keeps HardKillSwitch Active, and marks Actor Faulted.
//   3. Step 3 failure (unapproved template IsApproved=false) rejects execution,
//      keeps HardKillSwitch Active, and marks Actor Faulted.
//   4. Step 5 failure (in-device egress IP mismatch or solid black hung frame)
//      immediately re-engages HardKillSwitch and transitions Actor to Faulted.
// ===========================================================================
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.SessionReset;

public sealed class SessionResetPipelineTests
{
    private static async Task<Socket> CreateLoopbackIpApiSocketAsync(string ip, bool hosting = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        var server = await acceptTask;
        listener.Stop();

        string json = $$"""
        {
          "status": "success",
          "countryCode": "VN",
          "timezone": "Asia/Ho_Chi_Minh",
          "isp": "VNPT VinaPhone",
          "org": "VNPT Corp",
          "as": "AS45899 VNPT Corp",
          "hosting": {{(hosting ? "true" : "false")}},
          "proxy": false,
          "query": "{{ip}}"
        }
        """;

        _ = Task.Run(async () =>
        {
            using (server)
            {
                await using var stream = new NetworkStream(server, ownsSocket: false);
                byte[] buf = new byte[1024];
                _ = await stream.ReadAsync(buf);
                byte[] body = Encoding.UTF8.GetBytes(json);
                string hdr =
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                    $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                await stream.WriteAsync(body);
                await stream.FlushAsync();
            }
        });

        return client;
    }

    private static byte[] BuildSyntheticPng(bool colorfulUi)
    {
        using var mat = new Mat(120, 80, MatType.CV_8UC3, new Scalar(0, 0, 0));
        if (colorfulUi)
        {
            Cv2.Rectangle(mat, new Rect(0, 0, 80, 40), new Scalar(35, 85, 238), -1);
            Cv2.Rectangle(mat, new Rect(8, 48, 64, 56), new Scalar(245, 245, 250), -1);
            Cv2.Circle(mat, new OpenCvSharp.Point(40, 76), 14, new Scalar(80, 190, 40), -1);
        }
        Cv2.ImEncode(".png", mat, out byte[] png);
        return png;
    }

    private sealed class RecordingHardwareOps(
        HardKillSwitch killSwitch,
        string         serial,
        string         inDeviceReportedIp,
        byte[]         screenPngBytes,
        string         pidOutput = "18421") : ISessionResetHardwareOperations
    {
        public List<(string Command, KillSwitchState KillState)> ShellHistory { get; } = [];
        public List<(string RemotePath, KillSwitchState KillState)> PushedFiles { get; } = [];

        public string         InstalledPathOutput { get; set; } = "package:/data/app/com.shopee.vn/base.apk\n";

        public ValueTask<string> ExecuteShellAsync(string s, string command, CancellationToken ct)
        {
            var ks = killSwitch.GetState(serial);
            ShellHistory.Add((command, ks));

            if (command.StartsWith("pm path ", StringComparison.Ordinal))
                return ValueTask.FromResult(InstalledPathOutput);

            if (command.Contains("pm clear com.shopee.vn", StringComparison.Ordinal) &&
                !command.StartsWith("su -c", StringComparison.Ordinal))
                return ValueTask.FromResult("Success\n");

            if (command.Contains("pm install-create", StringComparison.Ordinal))
                return ValueTask.FromResult("Success: created install session [987654]\n");

            if (command.Contains("pm install-write", StringComparison.Ordinal) ||
                command.Contains("pm install-commit", StringComparison.Ordinal))
                return ValueTask.FromResult("Success\n");

            if (command.Contains("pm list packages -i", StringComparison.Ordinal))
                return ValueTask.FromResult("package:com.shopee.vn  installer=com.android.vending\n");

            if (command.Contains("ip-api.com/line", StringComparison.Ordinal))
                return ValueTask.FromResult($"{inDeviceReportedIp}\n");

            if (command.StartsWith("pidof ", StringComparison.Ordinal))
                return ValueTask.FromResult($"{pidOutput}\n");

            return ValueTask.FromResult(string.Empty);
        }

        public ValueTask PushFileAsync(string s, string remotePath, byte[] data, string unixOctalMode, CancellationToken ct)
        {
            PushedFiles.Add((remotePath, killSwitch.GetState(serial)));
            return ValueTask.CompletedTask;
        }

        public Task<bool> EnsureUsbTunnelAsync(string s, CancellationToken ct) => Task.FromResult(true);

        public IReadOnlyList<(string FileName, byte[] Bytes)> ResolvePackageApks(string packageName)
            => [("base.apk", [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00]), ("split_config.arm64_v8a.apk", [0x50, 0x4B, 0x03, 0x04])];

        public Task<double?> MeasureFrameColorStdDevAsync(string s, CancellationToken ct)
            => Task.FromResult(H264FrameDecoder.ComputeImageColorStdDev(screenPngBytes));
    }

    // -----------------------------------------------------------------------
    // 1. Happy Path: Invariant Steps 1->6, KillSwitch Active in Steps 1..4,
    //    Play Store installer (-i "com.android.vending"), Ready in Step 6
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HappyPath_ExecutesSteps1To6_KeepsKillSwitchLockedThroughStep4_UsesVendingInstaller_AndTransitionsToReady()
    {
        const string serial = "RESET-HAPPY-01";
        const string oldIp  = "118.69.10.20";
        const string newIp  = "171.224.88.99";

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
                Id = "prx-reset-1", Name = "VNPT 1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801
            });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                = "tpl-approved-01",
                Name              = "Shopee Approved Profile",
                IsApproved        = true,
                TargetPackagesCsv = "com.shopee.vn",
                Locale            = "vi-VN"
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial             = serial,
                AssignedProxyId    = "prx-reset-1",
                ApprovedTemplateId = "tpl-approved-01",
                LastKnownIp        = oldIp,
                NetworkMode        = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.Release(serial); // Start from an active session before reset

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

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(
                true, newIp, oldIp, "AS45899", "VNPT VinaPhone", true, 18, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(newIp, hosting: false)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            proxyFactoryOverride:     proxyFactory,
            pcWanIpOverride:          _ => Task.FromResult("14.161.1.1"));

        var hw = new RecordingHardwareOps(
            killSwitch,
            serial,
            inDeviceReportedIp: newIp,
            screenPngBytes:     BuildSyntheticPng(colorfulUi: true));

        var observedSteps = new List<(int Step, KillSwitchState KillState)>();
        var orchestrator = new DeviceSessionResetOrchestrator(
            scopeFactory:           sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch:             killSwitch,
            supervisor:             supervisor,
            netCoordinator:         netCoord,
            proxyFactory:           proxyFactory,
            hardwareOperations:     hw,
            log:                    TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride:        _ => Task.FromResult("14.161.1.1"),
            stepInvariantObserver:  (step, ks) =>
            {
                if (observedSteps.Count == 0 || observedSteps[^1].Step != step)
                    observedSteps.Add((step, ks));
            });

        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeTrue(outcome.Message);
        outcome.CompletedSteps.Should().Be(6);
        outcome.ReadyForNextSession.Should().BeTrue();
        outcome.NewIp.Should().Be(newIp);
        actor.GetSnapshot().State.Should().Be(DeviceLifecycleState.Ready);

        // Invariant 1: Exact step sequence 1 -> 2 -> 3 -> 4 -> 5 -> 6
        observedSteps.Select(x => x.Step).Should().Equal(1, 2, 3, 4, 5, 6);

        // Invariant 2: HardKillSwitch MUST be Active across Steps 1, 2, 3, and 4, and Released in Step 5 & 6!
        observedSteps.Single(x => x.Step == 1).KillState.Should().Be(KillSwitchState.Active);
        observedSteps.Single(x => x.Step == 2).KillState.Should().Be(KillSwitchState.Active);
        observedSteps.Single(x => x.Step == 3).KillState.Should().Be(KillSwitchState.Active);
        observedSteps.Single(x => x.Step == 4).KillState.Should().Be(KillSwitchState.Active);
        observedSteps.Single(x => x.Step == 5).KillState.Should().Be(KillSwitchState.Released);

        // Every APK push and pm install command in Step 4 MUST have happened while HardKillSwitch was Active
        hw.PushedFiles.Should().HaveCount(2);
        hw.PushedFiles.Should().OnlyContain(p => p.KillState == KillSwitchState.Active);

        var installCreateCmd = hw.ShellHistory.Single(c => c.Command.Contains("pm install-create", StringComparison.Ordinal));
        installCreateCmd.Command.Should().Contain("-i \"com.android.vending\"");
        installCreateCmd.KillState.Should().Be(KillSwitchState.Active);
        hw.ShellHistory.Should().NotContain(h => h.Command.Contains("input keyevent", StringComparison.OrdinalIgnoreCase));

        // Audit row persisted in SQLite
        using (var check = sp.CreateScope())
        {
            var db = check.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var audit = await db.SessionResetAudits.SingleAsync();
            audit.Success.Should().BeTrue();
            audit.OldIp.Should().Be(oldIp);
            audit.NewIp.Should().Be(newIp);
            audit.PlayStoreInstallerVerified.Should().BeTrue();
            audit.InDeviceIpVerified.Should().BeTrue();
            audit.AppLaunchAndFrameVerified.Should().BeTrue();
        }
    }

    // -----------------------------------------------------------------------
    // 2. Step 2 Failure (Unchanged IP or Hosting IP) -> Blocks Ready, Keeps KillSwitch Locked
    // -----------------------------------------------------------------------
    [Theory]
    [InlineData("118.69.10.20", false)] // Unchanged IP == OldIp
    [InlineData("103.55.66.77", true)]  // Datacenter/Hosting IP ("hosting": true)
    public async Task Step2Failure_BlocksTransitionToReady_AndKeepsKillSwitchLocked(string candidateIp, bool isHosting)
    {
        string serial = $"RESET-S2-{Guid.NewGuid():N}"[..18];
        const string oldIp = "118.69.10.20";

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
            db.ProxyProfiles.Add(new ProxyProfileEntity { Id = "p1", Name = "P1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 1080 });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity { Id = "tpl-1", Name = "Approved", IsApproved = true });
            db.Devices.Add(new DeviceEntity { Serial = serial, AssignedProxyId = "p1", ApprovedTemplateId = "tpl-1", LastKnownIp = oldIp });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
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

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(true, candidateIp, oldIp, "AS45899", "VNPT", true, 20, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(candidateIp, hosting: isHosting)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch, supervisor, TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false, proxyFactoryOverride: proxyFactory);

        var hw = new RecordingHardwareOps(killSwitch, serial, candidateIp, BuildSyntheticPng(colorfulUi: true));
        var orchestrator = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch, supervisor, netCoord, proxyFactory, hw,
            TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeFalse();
        outcome.FailedStep.Should().Be(2);
        outcome.ReadyForNextSession.Should().BeFalse();
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
        actor.GetSnapshot().State.Should().Be(DeviceLifecycleState.Faulted);
        hw.PushedFiles.Should().BeEmpty(because: "Step 3 and Step 4 must never run when Step 2 fails");
    }

    // -----------------------------------------------------------------------
    // 3. Step 3 Failure (IsApproved == false) -> Rejects Before Uninstall
    // -----------------------------------------------------------------------
    [Fact]
    public async Task Step3Failure_UnapprovedTemplate_IsRejected_AndKeepsKillSwitchLocked()
    {
        const string serial = "RESET-UNAPPROVED";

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
            db.ProxyProfiles.Add(new ProxyProfileEntity { Id = "p1", Name = "P1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 1080 });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id         = "tpl-unapproved",
                Name       = "Draft Profile",
                IsApproved = false
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial             = serial,
                AssignedProxyId    = "p1",
                ApprovedTemplateId = "tpl-unapproved",
                LastKnownIp        = "118.69.1.1"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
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

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(true, "171.224.9.9", "118.69.1.1", "AS45899", "VNPT", true, 20, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync("171.224.9.9", hosting: false)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch, supervisor, TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false, proxyFactoryOverride: proxyFactory);

        var hw = new RecordingHardwareOps(killSwitch, serial, "171.224.9.9", BuildSyntheticPng(colorfulUi: true));
        var orchestrator = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch, supervisor, netCoord, proxyFactory, hw,
            TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeFalse();
        outcome.FailedStep.Should().Be(3);
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active);
        actor.GetSnapshot().State.Should().Be(DeviceLifecycleState.Faulted);
        hw.ShellHistory.Should().NotContain(c => c.Command.Contains("pm uninstall", StringComparison.Ordinal));
    }

    // -----------------------------------------------------------------------
    // 4. Step 5 Failure (In-Device IP Mismatch OR Black Screen Frame) ->
    //    Re-engages HardKillSwitch & Transitions Actor to Faulted (Never Ready)
    // -----------------------------------------------------------------------
    [Theory]
    [InlineData("14.161.99.99", true,  "18421")] // In-device egress IP leaked / mismatched NewIp!
    [InlineData("171.224.77.88", false, "18421")] // Solid black hung screen (Color StdDev == 0.0)!
    [InlineData("171.224.77.88", true,  "")]      // App crashed (pidof empty)!
    public async Task Step5Failure_ReEngagesHardKillSwitch_AndBlocksTransitionToReady(
        string inDeviceEgressIp, bool colorfulFrame, string pidOutput)
    {
        string serial = $"RESET-S5-{Guid.NewGuid():N}"[..18];
        const string newIp = "171.224.77.88";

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
            db.ProxyProfiles.Add(new ProxyProfileEntity { Id = "p1", Name = "P1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 1080 });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity { Id = "tpl-1", Name = "Approved", IsApproved = true });
            db.Devices.Add(new DeviceEntity { Serial = serial, AssignedProxyId = "p1", ApprovedTemplateId = "tpl-1", LastKnownIp = "118.69.1.1" });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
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

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(true, newIp, "118.69.1.1", "AS45899", "VNPT", true, 20, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(newIp, hosting: false)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch, supervisor, TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false, proxyFactoryOverride: proxyFactory);

        var hw = new RecordingHardwareOps(
            killSwitch,
            serial,
            inDeviceReportedIp: inDeviceEgressIp,
            screenPngBytes:     BuildSyntheticPng(colorfulUi: colorfulFrame),
            pidOutput:          pidOutput);

        var orchestrator = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch, supervisor, netCoord, proxyFactory, hw,
            TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeFalse();
        outcome.FailedStep.Should().Be(5);
        outcome.ReadyForNextSession.Should().BeFalse();
        outcome.KillSwitchLocked.Should().BeTrue();
        killSwitch.GetState(serial).Should().Be(KillSwitchState.Active,
            because: "Step 5 failure must immediately re-engage HardKillSwitch");
        actor.GetSnapshot().State.Should().Be(DeviceLifecycleState.Faulted,
            because: "Step 5 failure must transition Actor to Faulted and never Ready");
    }

    // -----------------------------------------------------------------------
    // 5. Smart Fast-Wipe (ForceReinstallApks == false):
    //    - When app is already installed: runs pm clear while KillSwitch Active,
    //      NEVER runs pm uninstall or pushes APKs over USB, preserves natural install,
    //      and transitions to Ready!
    //    - When app is missing on a fresh phone: auto-installs APKs from PC with
    //      installer=com.android.vending!
    // -----------------------------------------------------------------------
    [Theory]
    [InlineData(true)]  // App already installed on phone -> 0 APK pushes, pm clear only
    [InlineData(false)] // Fresh phone without app -> auto-installs 2 split APKs from PC
    public async Task SmartFastWipe_PreservesInstalledApk_OrAutoInstallsWhenMissing(bool appAlreadyInstalled)
    {
        string serial = $"RESET-FAST-{Guid.NewGuid():N}"[..18];
        const string oldIp = "118.69.10.20";
        const string newIp = "171.224.66.55";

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
                Id = "p-fast", Name = "VNPT Fast", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801
            });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                 = "tpl-smart-fast",
                Name               = "Smart Fast Wipe",
                IsApproved         = true,
                ForceReinstallApks = false,
                TargetPackagesCsv  = "com.shopee.vn"
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial             = serial,
                AssignedProxyId    = "p-fast",
                ApprovedTemplateId = "tpl-smart-fast",
                LastKnownIp        = oldIp,
                NetworkMode        = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.Release(serial);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "Redmi Note 8", "Xiaomi", 1080, 2340, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            killSwitch);
        actor.MarkBootstrapped();
        supervisor.Register(actor);

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(true, newIp, oldIp, "AS45899", "VNPT", true, 16, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(newIp, hosting: false)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch, supervisor, TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false, proxyFactoryOverride: proxyFactory);

        var hw = new RecordingHardwareOps(killSwitch, serial, newIp, BuildSyntheticPng(colorfulUi: true))
        {
            InstalledPathOutput = appAlreadyInstalled ? "package:/data/app/com.shopee.vn/base.apk\n" : string.Empty
        };

        var orchestrator = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch, supervisor, netCoord, proxyFactory, hw,
            TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeTrue(outcome.Message);
        outcome.ReadyForNextSession.Should().BeTrue();
        outcome.NewIp.Should().Be(newIp);
        actor.GetSnapshot().State.Should().Be(DeviceLifecycleState.Ready);

        if (appAlreadyInstalled)
        {
            hw.PushedFiles.Should().BeEmpty(because: "Smart Fast-Wipe must NOT push 180MB APKs over USB when Shopee is already installed");
            hw.ShellHistory.Should().NotContain(c => c.Command.Contains("pm uninstall", StringComparison.Ordinal));
            hw.ShellHistory.Should().Contain(c =>
                c.Command.Contains("pm clear com.shopee.vn", StringComparison.Ordinal) &&
                !c.Command.StartsWith("su -c", StringComparison.Ordinal) &&
                c.KillState == KillSwitchState.Active);
        }
        else
        {
            hw.PushedFiles.Should().HaveCount(2, because: "Smart Fast-Wipe must auto-install APKs when missing on a fresh phone");
            hw.ShellHistory.Should().Contain(c => c.Command.Contains("pm install-create -r -i \"com.android.vending\"", StringComparison.Ordinal));
        }
    }

    // -----------------------------------------------------------------------
    // 6. User clicks "Rotate IP" and immediately clicks "Reset 6 Bước":
    //    - In-flight Rotate IP is preempted and NEVER releases HardKillSwitch during Step 3!
    //    - Step 2 recognizes the freshly rotated IP against the pre-rotation baseline IP!
    // -----------------------------------------------------------------------
    [Fact]
    public async Task RotateIpThenImmediatelyResetSession_PreemptsInFlightRotate_KeepsKillSwitchLockedInStep3_AndSucceeds()
    {
        const string serial = "RESET-AFTER-ROTATE-01";
        const string oldIp  = "42.119.59.135";
        const string newIp  = "171.246.216.2";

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
                Id = "p-rot", Name = "VNPT Rotate", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801
            });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                 = "tpl-fast",
                Name               = "Fast Wipe",
                IsApproved         = true,
                ForceReinstallApks = false,
                TargetPackagesCsv  = "com.shopee.vn"
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial             = serial,
                AssignedProxyId    = "p-rot",
                ApprovedTemplateId = "tpl-fast",
                LastKnownIp        = oldIp,
                NetworkMode        = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.Release(serial);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "Redmi Note 8", "Xiaomi", 1080, 2340, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            killSwitch);
        actor.MarkBootstrapped();
        supervisor.Register(actor);

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(true, newIp, oldIp, "AS45899", "VNPT", true, 18, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(newIp, hosting: false)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback:   false,
            shellExecutorOverride:      (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride:       proxyFactory,
            pcWanIpOverride:            _ => Task.FromResult("14.161.1.1"));

        var hw = new RecordingHardwareOps(killSwitch, serial, newIp, BuildSyntheticPng(colorfulUi: true));
        var orchestrator = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch, supervisor, netCoord, proxyFactory, hw,
            TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        // 1. User clicks "Rotate IP" and it completes (updating dev.LastKnownIp = newIp)
        var rotRes = await netCoord.ApplyAndVerifyDeviceNetworkAsync(serial, forceRotate: true);
        rotRes.Success.Should().BeTrue();
        rotRes.PublicIp.Should().Be(newIp);

        // 2. Immediately after, user clicks "Reset 6 Bước" (while provider is still on newIp)
        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeTrue(outcome.Message);
        outcome.CompletedSteps.Should().Be(6);
        outcome.OldIp.Should().Be(oldIp);
        outcome.NewIp.Should().Be(newIp);
        outcome.ReadyForNextSession.Should().BeTrue();
    }

    [Fact]
    public async Task Step3Failure_UnrootedDeviceEmitsNoRootMarker_FailsLoudly()
    {
        const string serial = "RESET-NOROOT-S3";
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
            db.ProxyProfiles.Add(new ProxyProfileEntity { Id = "p-nr", Name = "P", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801 });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id = "tpl-nr", Name = "NR", IsApproved = true, RotateSsaidAndGaid = true, TargetPackagesCsv = "com.shopee.vn"
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial = serial, AssignedProxyId = "p-nr", ApprovedTemplateId = "tpl-nr", LastKnownIp = "1.1.1.1"
            });
            await db.SaveChangesAsync();
        }

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "Redmi Note 8", "Xiaomi", 1080, 2340, 10801),
            Substitute.For<IHardwareInputSink>(), Substitute.For<IVideoFrameSource>(), Substitute.For<IUpstreamProxy>(), ks);
        actor.MarkBootstrapped();
        supervisor.Register(actor);

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new IpRotationResult(true, "171.224.20.20", "1.1.1.1", "AS45899", "VNPT", true, 18, "Asia/Ho_Chi_Minh")));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync("171.224.20.20", hosting: false)));
        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks, supervisor, TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false, proxyFactoryOverride: proxyFactory);

        var hw = Substitute.For<ISessionResetHardwareOperations>();
        hw.ResolvePackageApks("com.shopee.vn").Returns([("base.apk", [0x50, 0x4B])]);
        hw.ExecuteShellAsync(serial, Arg.Any<string>(), Arg.Any<CancellationToken>())
          .Returns(ci =>
          {
              string cmd = ci.ArgAt<string>(1);
              if (cmd.StartsWith("pm path ", StringComparison.Ordinal)) return ValueTask.FromResult("package:/base.apk\n");
              if (cmd.Contains("pm clear ", StringComparison.Ordinal) && cmd.Contains("set-installer", StringComparison.Ordinal)) return ValueTask.FromResult("Success\n");
              if (cmd.Contains("BP_ID_NO_ROOT", StringComparison.Ordinal)) return ValueTask.FromResult("BP_ID_NO_ROOT\n");
              return ValueTask.FromResult(string.Empty);
          });

        var orchestrator = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            ks, supervisor, netCoord, proxyFactory, hw,
            TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var outcome = await orchestrator.ExecuteResetAsync(serial);
        outcome.Success.Should().BeFalse();
        outcome.FailedStep.Should().Be(3);
        outcome.Message.Should().Contain("Root");
        ks.GetState(serial).Should().Be(KillSwitchState.Active);
    }

    // -----------------------------------------------------------------------
    // Step 2 Proxy Cooldown Heartbeat: Slow RotateIpAsync streams live ticks
    // -----------------------------------------------------------------------
    [Fact]
    public async Task SlowStep2Rotation_StreamsElapsedHeartbeatProgress_WithoutDuplicatingStepInvariantsOrRacingStep3()
    {
        const string serial = "RESET-HB-01";
        const string oldIp  = "118.69.10.21";
        const string newIp  = "171.224.88.100";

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
                Id = "prx-hb-1", Name = "VNPT HB", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801
            });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                = "tpl-hb-01",
                Name              = "Shopee HB Template",
                IsApproved        = true,
                TargetPackagesCsv = "com.shopee.vn",
                Locale            = "vi-VN"
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial             = serial,
                AssignedProxyId    = "prx-hb-1",
                ApprovedTemplateId = "tpl-hb-01",
                LastKnownIp        = oldIp,
                NetworkMode        = "pc-proxy"
            });
            await db.SaveChangesAsync();
        }

        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        killSwitch.Release(serial);

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "Pixel 3 XL", "Google", 1440, 2960, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            killSwitch);
        actor.MarkBootstrapped();
        supervisor.Register(actor);

        async Task<IpRotationResult> DelayRotateAsync(CancellationToken tok)
        {
            await Task.Delay(180, tok);
            return new IpRotationResult(
                true, newIp, oldIp, "AS45899", "VNPT VinaPhone", true, 18, "Asia/Ho_Chi_Minh");
        }

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(ci => new ValueTask<IpRotationResult>(DelayRotateAsync(ci.Arg<CancellationToken>())));
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateLoopbackIpApiSocketAsync(newIp, hosting: false)));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            killSwitch,
            supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            proxyFactoryOverride:     proxyFactory,
            pcWanIpOverride:          _ => Task.FromResult("14.161.1.1"));

        var hw = new RecordingHardwareOps(
            killSwitch,
            serial,
            inDeviceReportedIp: newIp,
            screenPngBytes:     BuildSyntheticPng(colorfulUi: true));

        var publishedLock = new object();
        var published = new List<SessionResetProgressDto>();
        var telemetry = Substitute.For<ITelemetryPublisher>();
        telemetry.PublishAsync(TelemetryEvents.OnSessionResetProgress, Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (ci.ArgAt<object?>(1) is SessionResetProgressDto dto)
                {
                    lock (publishedLock)
                        published.Add(dto);
                }
                return Task.CompletedTask;
            });

        var rawInvariantCalls = new List<(int Step, KillSwitchState KillState)>();
        var orchestrator = new DeviceSessionResetOrchestrator(
            scopeFactory:             sp.GetRequiredService<IServiceScopeFactory>(),
            killSwitch:               killSwitch,
            supervisor:               supervisor,
            netCoordinator:           netCoord,
            proxyFactory:             proxyFactory,
            hardwareOperations:       hw,
            log:                      TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs:   5,
            pcWanIpOverride:          _ => Task.FromResult("14.161.1.1"),
            stepInvariantObserver:    (step, ksState) => rawInvariantCalls.Add((step, ksState)),
            telemetry:                telemetry,
            step2HeartbeatIntervalMs: 25);

        var outcome = await orchestrator.ExecuteResetAsync(serial);

        outcome.Success.Should().BeTrue(outcome.Message);
        rawInvariantCalls.Count(x => x.Step == 2).Should().Be(3, "heartbeat ticks must not invoke extra step invariants beyond Step 2 entry/completion");
        rawInvariantCalls.Where(x => x.Step <= 4).Should().OnlyContain(x => x.KillState == KillSwitchState.Active);

        List<SessionResetProgressDto> snapshot;
        lock (publishedLock)
            snapshot = [.. published];

        var heartbeatTicks = snapshot
            .Where(p => p.Step == 2 && p.Status == "Running" && p.StepTitle.Contains("s)", StringComparison.Ordinal))
            .ToList();
        heartbeatTicks.Count.Should().BeGreaterThanOrEqualTo(2);
        heartbeatTicks.Should().OnlyContain(p => p.KillSwitchLocked && p.Message.Contains("Bước 2/6", StringComparison.Ordinal));

        int firstStep3Idx = snapshot.FindIndex(p => p.Step == 3);
        firstStep3Idx.Should().BeGreaterThan(0);
        snapshot.Skip(firstStep3Idx).Should().NotContain(p => p.Step == 2);
    }
}
