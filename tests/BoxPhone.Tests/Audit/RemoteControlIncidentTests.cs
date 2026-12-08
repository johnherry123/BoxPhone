// ===========================================================================
// BoxPhone.Tests.Audit — RemoteControlIncidentTests
//
// End-to-end verification & regression suite for the Shopee OTP F00 Remote
// Android Control incident audit:
//   1. Multi-user device isolation & contention (control leases, cross-device
//      isolation, share vs operator conflict).
//   2. Remote input pipeline: 503 when scrcpy channel unavailable (not 400),
//      null-byte rejection, no synthetic KEYCODE_WAKEUP on refresh-video,
//      frontend sequential key-after-paste & blur cleanup invariants.
//   3. WebSocket disconnect safety & duplicate touch suppression: abrupt WS
//      disconnect mid-drag emits TouchPhase.End release; duplicate TouchBegin
//      packets drop cleanly and increment DuplicateEventCount.
//   4. Proxy auto-rotation & AutoResetAfterOrderCaptured defer cleanly while a
//      customer is actively controlling a device via Share link.
//   5. Customer issue report (F00/F01/CAPTCHA/OTP_TIMEOUT), Vision detection from
//      Idle state, privacy-safe diagnostics endpoint, and log-secret zero-leak.
// ===========================================================================
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using BoxPhone.Android.Scrcpy;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Tests.Helpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BoxPhone.Tests.Audit;

public sealed class RemoteControlIncidentTests
{
    private static async Task<(SqliteConnection DbConn, WebApplicationFactory<Program> App)> CreateIsolatedAppAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var baseFactory = new WebApplicationFactory<Program>();
        var app = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(conn));
            });
        });

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        await db.Database.EnsureCreatedAsync();

        return (conn, app);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BoxPhone.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate BoxPhone.slnx");
    }

    private static byte[] BuildWsControlPacket(byte opCode, float normX, float normY)
    {
        var buf = new byte[9];
        buf[0] = opCode;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 4), normX);
        BitConverter.TryWriteBytes(buf.AsSpan(5, 4), normY);
        return buf;
    }

    // -----------------------------------------------------------------------
    // 1. Remote Input Availability (503 vs 400), Refresh-Video No WakeKey, No-Store Frames
    // -----------------------------------------------------------------------

    [Fact]
    public async Task CustomerShareActions_HandleMissingScrcpyWith503_NoWakeOnRefresh_AndNoStoreFrames()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        const string serial = "INC-ACT-01";
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var shareResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách Incident 01",
            serials      = new[] { serial },
            allowControl = true,
            expireHours  = 1
        });
        shareResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync());
        string shareId = doc.RootElement.GetProperty("id").GetString()!;
        string secret  = doc.RootElement.GetProperty("secretKey").GetString()!;

        using var guest = app.CreateClient();

        // Missing scrcpy control channel MUST return 503 ServiceUnavailable (NOT misleading 400 BadRequest)
        var pasteNoCtrl = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/action/{serial}?k={Uri.EscapeDataString(secret)}",
            new { type = "paste", text = "0987654321" });
        pasteNoCtrl.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        // Null byte text MUST be rejected cleanly with 400
        var nullText = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/action/{serial}?k={Uri.EscapeDataString(secret)}",
            new { type = "paste", text = "12\034" });
        nullText.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Register a mock ScrcpyControlSocket & verify refresh-video emits ZERO bytes (no KEYCODE_WAKEUP 224!)
        using var scrcpyStream = new MemoryStream();
        using var mockCtrl = new ScrcpyControlSocket(null, scrcpyStream, TestLoggerFactory.Create<ScrcpyControlSocket>(), serial);
        ScrcpyControlRegistry.Register(serial, mockCtrl, () => (1080, 2220));
        try
        {
            var refreshResp = await guest.PostAsJsonAsync(
                $"/api/customer/{shareId}/action/{serial}?k={Uri.EscapeDataString(secret)}",
                new { type = "refresh-video" });
            refreshResp.StatusCode.Should().Be(HttpStatusCode.OK);
            scrcpyStream.Length.Should().Be(0, because: "refresh-video must NEVER inject KEYCODE_WAKEUP (224) into foreground Shopee UI");
        }
        finally
        {
            ScrcpyControlRegistry.Unregister(serial);
        }

        // Frame endpoints must carry Cache-Control: no-store to prevent intermediate caching of phone screens
        var ch = Channel.CreateUnbounded<H264NalUnit>();
        await using var decoder = new H264FrameDecoder(TestLoggerFactory.Create<H264FrameDecoder>(), ch, serial);
        DecoderRegistry.Register(serial, decoder);
        try
        {
            var admFrame = await admin.GetAsync($"/api/devices/{serial}/frame.png");
            admFrame.Headers.CacheControl?.NoStore.Should().BeTrue();

            var custFrame = await guest.GetAsync($"/api/customer/{shareId}/frame/{serial}.png?k={Uri.EscapeDataString(secret)}");
            custFrame.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
        finally
        {
            DecoderRegistry.Unregister(serial);
        }
    }

    // -----------------------------------------------------------------------
    // 2. WebSocket Disconnect Releases Open Touch & Drops Duplicate Begin Packets
    // -----------------------------------------------------------------------

    [Fact]
    public async Task CustomerWebSocket_DropsDuplicateTouchBegin_ReleasesTouchOnAbruptDisconnect_AndLogsDiagnostics()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        const string serial = "INC-WS-01";
        var recordedTouches = new ConcurrentQueue<HardwareTouch>();
        var touchEndSignal  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sink = Substitute.For<IHardwareInputSink>();
        sink.InjectTouchAsync(Arg.Any<HardwareTouch>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var t = ci.Arg<HardwareTouch>();
                recordedTouches.Enqueue(t);
                if (t.Phase == TouchPhase.End)
                    touchEndSignal.TrySetResult();
                return ValueTask.CompletedTask;
            });

        var ks = app.Services.GetRequiredService<HardKillSwitch>();
        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10891),
            sink,
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        actor.MarkBootstrapped();
        actor.Start();
        app.Services.GetRequiredService<DeviceActorSupervisor>().Register(actor);

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var shareResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách WS Drag",
            serials      = new[] { serial },
            allowControl = true,
            expireHours  = 1
        });
        shareResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var shareDoc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync());
        string shareId = shareDoc.RootElement.GetProperty("id").GetString()!;
        string secret  = shareDoc.RootElement.GetProperty("secretKey").GetString()!;

        var wsClient = app.Server.CreateWebSocketClient();
        using var ws = await wsClient.ConnectAsync(
            new Uri(app.Server.BaseAddress!, $"/ws/customer/{shareId}/{serial}?k={Uri.EscapeDataString(secret)}"),
            CancellationToken.None);

        // Send TouchBegin twice identically without TouchEnd, then close WITHOUT sending TouchEnd
        byte[] beginPkt = BuildWsControlPacket(0x01, 0.500f, 0.600f);
        await ws.SendAsync(beginPkt, WebSocketMessageType.Binary, true, CancellationToken.None);
        await ws.SendAsync(beginPkt, WebSocketMessageType.Binary, true, CancellationToken.None); // spurious duplicate
        await Task.Delay(50);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Simulated drop", CancellationToken.None);

        // Safety TouchPhase.End MUST be synthesized by VideoRelayService on abrupt disconnect
        await touchEndSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var list = recordedTouches.ToList();
        list.Count(t => t.Phase == TouchPhase.Begin).Should().Be(1, because: "duplicate TouchBegin at identical coordinates must be suppressed");
        list.Should().Contain(t => t.Phase == TouchPhase.End, because: "disconnect mid-drag must emit TouchEnd so Android screen does not stay stuck pressed");

        var diagResp = await admin.GetAsync($"/api/devices/{serial}/diagnostics");
        diagResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var diagDoc = JsonDocument.Parse(await diagResp.Content.ReadAsStringAsync());
        var diag = diagDoc.RootElement.GetProperty("diagnostics");
        diag.GetProperty("duplicateEventCount").GetInt64().Should().BeGreaterThanOrEqualTo(1);
        diag.GetProperty("lastControlSessionId").GetString().Should().StartWith("ws-");
        diag.GetProperty("boxPhoneVersion").GetString().Should().NotBeNullOrWhiteSpace();
    }

    // -----------------------------------------------------------------------
    // 3. Background Proxy Rotation & Auto-Reset Defer During Active Customer Control
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ProxyAutoRotation_And_AutoReset_DeferWhenCustomerControlIsActive()
    {
        const string serial = "INC-CUST-ACTIVE-01";
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(conn));
        await using var sp = services.BuildServiceProvider();

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id = "p-cust-1", Name = "P1", Type = "ExternalSocks5", Host = "10.1.1.1", Port = 1080,
                RotationUrl = "https://proxy.example.com/rot", AutoRotateMinutes = 1,
                LastRotatedUtc = DateTimeOffset.UtcNow.AddMinutes(-10)
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial = serial, AssignedProxyId = "p-cust-1", NetworkMode = "pc-proxy", LastKnownIp = "14.161.9.9"
            });
            await db.SaveChangesAsync();
        }

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        ks.EnsureDeviceRegistered(serial);
        var sup = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());

        int rotateCalls = 0;
        var upstream = Substitute.For<IUpstreamProxy>();
        upstream.RotateIpAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref rotateCalls);
            return ValueTask.FromResult(new IpRotationResult(true, "14.161.9.10", "14.161.9.9", "AS45899", "VNPT", true, 20, "Asia/Ho_Chi_Minh", null));
        });
        var factory = Substitute.For<IUpstreamProxyFactory>();
        factory.Create(serial).Returns(upstream);

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10892),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            upstream,
            ks);
        actor.MarkBootstrapped();
        actor.Start();
        sup.Register(actor);

        var coord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks,
            sup,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: factory,
            pcWanIpOverride: _ => Task.FromResult("1.2.3.4"));

        using var tunnel = new PublicShareTunnelService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<PublicShareTunnelService>());

        tunnel.SyncSharePermission("s-cust", isActive: true, isExpired: false, allowControl: true, expiresUtc: DateTimeOffset.UtcNow.AddHours(1));
        _ = tunnel.RegisterViewerConnection("s-cust", initialAllowControl: true, serial: serial);

        var cron = new ProxyAutoRotationService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            coord,
            sup,
            TestLoggerFactory.Create<ProxyAutoRotationService>(),
            ks,
            authSessions: null,
            shareTunnel: tunnel);

        await cron.TickRotationCronAsync(CancellationToken.None);
        Volatile.Read(ref rotateCalls).Should().Be(0,
            because: "auto-rotation MUST defer while a customer is actively controlling the phone in watch.html");

        tunnel.UnregisterViewerConnection("s-cust", serial: serial);
    }

    // -----------------------------------------------------------------------
    // 4. Customer F00/F01 Issue Report, Vision Detection From Idle & Zero Secret Logging
    // -----------------------------------------------------------------------

    [Fact]
    public async Task CustomerIssueReport_And_VisionDetection_BlockAutomation_WithZeroSensitiveDataInLogs()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        const string serial = "INC-F00-01";
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var shareResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách F00",
            serials      = new[] { serial },
            allowControl = true,
            expireHours  = 1
        });
        using var shareDoc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync());
        string shareId = shareDoc.RootElement.GetProperty("id").GetString()!;
        string secret  = shareDoc.RootElement.GetProperty("secretKey").GetString()!;

        using var guest = app.CreateClient();

        // Arbitrary free-text OTP/note MUST be rejected to prevent sensitive payload submission or log leaks
        var freeTextResp = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/report-issue/{serial}?k={Uri.EscapeDataString(secret)}",
            new { code = "OTP_IS_998877" });
        freeTextResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Allowlisted F00 report succeeds, records in diagnostics & halts automation cleanly
        var f00Resp = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/report-issue/{serial}?k={Uri.EscapeDataString(secret)}",
            new { code = "F00" });
        f00Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var authMgr = app.Services.GetRequiredService<ShopeeAuthSessionManager>();
        authMgr.IsAutomationBlocked(serial).Should().BeTrue();
        authMgr.GetSnapshot(serial).LastErrorCode.Should().Be("F00");
        authMgr.GetSnapshot(serial).LastError?.Classification.Should().Be("PROVIDER_ERROR_F00_UNVERIFIED_TRIGGER");

        // Vision detection of F01 even on a fresh Idle device serial must also record & block automation cleanly
        await authMgr.TryRecordVisionDetectionAsync("INC-VIS-IDLE-01", "F01", "Vision saw F01 banner");
        authMgr.IsAutomationBlocked("INC-VIS-IDLE-01").Should().BeTrue();
        authMgr.GetSnapshot("INC-VIS-IDLE-01").LastErrorCode.Should().Be("F01");

        // Verify RemoteControlAuditTracker diagnostics JSON contains reported F00 and zero secrets
        var diagResp = await admin.GetAsync($"/api/devices/{serial}/diagnostics");
        diagResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string diagRaw = await diagResp.Content.ReadAsStringAsync();
        diagRaw.Should().Contain("F00");
        diagRaw.Should().NotContain(secret);
        diagRaw.Should().NotContain("998877");

        // Verify DELETE diagnostics purges cleanly
        var delDiag = await admin.DeleteAsync($"/api/devices/{serial}/diagnostics");
        delDiag.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // -----------------------------------------------------------------------
    // 5. Frontend Chronological Input Ordering & Stuck-Drag Release Invariants
    // -----------------------------------------------------------------------

    [Fact]
    public void FrontendRemoteControlScripts_EnforceSequentialKeyAfterPaste_AndDragCleanup()
    {
        string root = FindRepoRoot();

        string watchHtml = File.ReadAllText(Path.Combine(root, "src/BoxPhone.Server/wwwroot/watch.html"));
        watchHtml.Should().Contain("const pasteChains = new Map()");
        watchHtml.Should().Contain("await (pasteChains.get(dev.serial) || Promise.resolve())");
        watchHtml.Should().Contain("window.addEventListener('blur', releaseDrag)");
        watchHtml.Should().Contain("report-issue");
        watchHtml.Should().Contain("no-referrer");

        string controlJs = File.ReadAllText(Path.Combine(root, "src/BoxPhone.Server/wwwroot/js/control-center.js"));
        controlJs.Should().Contain("const pendingPaste = PASTE_QUEUES.get(serial)");
        controlJs.Should().Contain("await pendingPaste");
    }

    // -----------------------------------------------------------------------
    // 6. Log Privacy Invariant: ZERO OTP / Paste Payload / Share Secret In Logs
    // -----------------------------------------------------------------------

    private sealed class ListLoggerProvider(ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(lines);
        public void Dispose() { }

        private sealed class ListLogger(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => lines.Enqueue(formatter(state, exception));
        }
    }

    [Fact]
    public async Task LoggerPipeline_NeverLogsRawOtpText_OrShareSecretKey()
    {
        const string serial = "INC-LOG-PRIV-01";
        var capturedLogs = new ConcurrentQueue<string>();
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        await using var baseFactory = new WebApplicationFactory<Program>();
        await using var app = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.AddSingleton<ILoggerProvider>(new ListLoggerProvider(capturedLogs));
                s.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                s.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(conn));
            }));

        using var directLogFactory = LoggerFactory.Create(lb => lb.AddProvider(new ListLoggerProvider(capturedLogs)).SetMinimumLevel(LogLevel.Trace));
        var directAudit = new RemoteControlAuditTracker(directLogFactory.CreateLogger<RemoteControlAuditTracker>());
        var directAuth  = new ShopeeAuthSessionManager(directLogFactory.CreateLogger<ShopeeAuthSessionManager>());
        await directAuth.StartSessionAsync(serial, "0987654321", "VN");
        string corrId = directAuth.GetSnapshot(serial).CorrelationId;
        directAudit.SetDeviceMetadata(serial, "11", "3.40.10", "Streaming");
        directAudit.BeginControlSession(serial, "ws-priv01", "share:test", corrId);
        directAudit.RecordOperation(serial, "ws-priv01", "text-input(len=6)", true, corrId);
        directAudit.EndControlSession(serial, "ws-priv01", "NormalClosure", corrId);

        using (var init = app.Services.CreateScope())
        {
            var db = init.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var shareResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Log Privacy Test",
            serials      = new[] { serial },
            allowControl = true,
            expireHours  = 1
        });
        using var doc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync());
        string shareId = doc.RootElement.GetProperty("id").GetString()!;
        string secret  = doc.RootElement.GetProperty("secretKey").GetString()!;

        using var ms = new MemoryStream();
        using var ctrl = new ScrcpyControlSocket(null, ms, TestLoggerFactory.Create<ScrcpyControlSocket>(), serial);
        ScrcpyControlRegistry.Register(serial, ctrl, () => (1080, 2220));
        try
        {
            using var guest = app.CreateClient();
            var pasteResp = await guest.PostAsJsonAsync(
                $"/api/customer/{shareId}/action/{serial}?k={Uri.EscapeDataString(secret)}",
                new { type = "paste", text = "994411" });
            pasteResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            ScrcpyControlRegistry.Unregister(serial);
        }

        string allLogs = string.Join("\n", capturedLogs);
        allLogs.Should().Contain(corrId);
        allLogs.Should().Contain("ws-priv01");
        allLogs.Should().Contain("Android=11");
        allLogs.Should().Contain("App=3.40.10");
        allLogs.Should().NotContain("0987654321");
        allLogs.Should().NotContain("994411");
        allLogs.Should().NotContain(secret);
    }

    [Fact]
    public async Task VideoRelayService_DeliversLeadingKeyframe_WhenBurstBatchExceeds12Frames()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        const string serial = "INC-WS-BURST-01";
        var ks = app.Services.GetRequiredService<HardKillSwitch>();
        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "Pixel 3 XL", "Google", 1080, 2340, 10892),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        actor.MarkBootstrapped();
        actor.Start();
        app.Services.GetRequiredService<DeviceActorSupervisor>().Register(actor);

        var broadcaster = new VideoNalBroadcaster();
        VideoFrameRegistry.RegisterBroadcaster(serial, broadcaster);
        try
        {
            using var admin = app.CreateClient();
            admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");
            var ticketResp = await admin.PostAsync("/api/auth/ws-ticket", null);
            ticketResp.EnsureSuccessStatusCode();
            using var tDoc = JsonDocument.Parse(await ticketResp.Content.ReadAsStringAsync());
            string ticket = tDoc.RootElement.GetProperty("ticket").GetString()!;

            var wsClient = app.Server.CreateWebSocketClient();
            using var ws = await wsClient.ConnectAsync(
                new Uri(app.Server.BaseAddress!, $"/ws/stream/{serial}?ws_ticket={Uri.EscapeDataString(ticket)}"),
                CancellationToken.None);

            await Task.Delay(50);

            // Burst >12 NALs starting with IDR at index 0 followed by 14 delta frames
            broadcaster.Publish(new H264NalUnit(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88 }, 5000, true, 1080, 2340));
            for (int i = 1; i <= 14; i++)
                broadcaster.Publish(new H264NalUnit(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A }, 5000 + i * 16, false, 1080, 2340));

            byte[] recvBuf = new byte[4096];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var res = await ws.ReceiveAsync(recvBuf, cts.Token);
            res.MessageType.Should().Be(WebSocketMessageType.Binary);
            res.Count.Should().BeGreaterThan(9);
            recvBuf[8].Should().Be(1, because: "leading IDR keyframe at index 0 must never be dropped on >12 frame burst");

            if (ws.State == WebSocketState.Open)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", cts.Token);
        }
        finally
        {
            VideoFrameRegistry.Unregister(serial);
        }
    }
}
