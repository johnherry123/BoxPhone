using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Orders;

public sealed class Batch6VisionSessionOrdersTests
{
    [Fact]
    public void H264Decoder_ResolveFfmpeg_RejectsScrcpyAvcodec63_AndHandlesShortNal_AndCachesSps()
    {
        string tmp = Directory.CreateTempSubdirectory("bpff63").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(tmp, "avcodec-63.dll"), [0]);
            H264FrameDecoder.ResolveFfmpegDirectory(baseDir: Path.GetTempPath(), envOverride: tmp)
                .Should().BeNull("only avcodec-61.dll matches FFmpeg.AutoGen 7.1.1 ABI");
        }
        finally { Directory.Delete(tmp, true); }

        var ch = Channel.CreateUnbounded<H264NalUnit>();
        var dec = new H264FrameDecoder(TestLoggerFactory.Create<H264FrameDecoder>(), ch, "DEC-1");

        long tick = 0;
        // 4-byte 3-byte start-code SPS packet ending at Length-1: i == Length-4 must still inspect it
        byte[] shortSps = [0x00, 0x00, 0x01, 0x67];
        dec.ShouldDecodeNalPacket(shortSps, VideoDecodePolicy.KeyframeThrottled, ref tick).Should().BeTrue();

        // Empty NAL ignored; standalone SPS without IsKeyFrame cached cleanly
        dec.CacheIdrFrame(new H264NalUnit(ReadOnlyMemory<byte>.Empty, 0, true, 1080, 2220));
        dec.CacheIdrFrame(new H264NalUnit(shortSps, 100, IsKeyFrame: false, 1080, 2220));
        var replay = dec.GetKeyframeReplayBuffer();
        replay.SpsPps.Should().Equal(shortSps);
        replay.LastIdr.Should().BeNull();
    }

    [Fact]
    public void Vision_SelectErrorCode_CaptchaCircuitBreaker_And_OcrBgrNormalization()
    {
        var detections = new List<UiDetection>
        {
            new(0, "button", 0.95f, new Rect(0, 0, 50, 20)),
            new(13, "shopee_error_f01", 0.72f, new Rect(10, 50, 200, 40)),
        };
        YoloOnnxVisionEngine.SelectErrorCode(detections).Should().Be(AppErrorCode.F01);

        YoloOnnxVisionEngine.SelectErrorCode([new(26, "shopee_error_f00", 0.81f, new Rect(10, 50, 200, 40))])
            .Should().Be(AppErrorCode.F00);

        var cb = new CaptchaCircuitBreaker();
        cb.Check([new(26, "shopee_error_f00", 0.80f, new Rect(0, 0, 20, 20))]).Triggered.Should().BeTrue();
        var mixed = new List<UiDetection>
        {
            new(10, "captcha_slider", 0.30f, new Rect(0, 0, 20, 20)),
            new(11, "captcha_puzzle", 0.85f, new Rect(20, 20, 40, 40)),
        };
        var res = cb.Check(mixed);
        res.Triggered.Should().BeTrue();
        res.Label.Should().Be("captcha_puzzle");

        using var gray = new Mat(24, 48, MatType.CV_8UC1, new Scalar(128));
        using var bgrFromGray = PaddleOcrOnnxEngine.EnsureThreeChannelBgr(gray);
        bgrFromGray.Type().Should().Be(MatType.CV_8UC3);

        using var bgra = new Mat(24, 48, MatType.CV_8UC4, new Scalar(10, 20, 30, 255));
        using var bgrFromBgra = PaddleOcrOnnxEngine.EnsureThreeChannelBgr(bgra);
        bgrFromBgra.Type().Should().Be(MatType.CV_8UC3);
    }

    [Fact]
    public void SessionReset_SanitizePackageName_BlocksTraversal()
    {
        AdbSessionResetHardwareOperations.SanitizePackageName("..").Should().BeEmpty();
        AdbSessionResetHardwareOperations.SanitizePackageName(".foo.bar").Should().BeEmpty();
        AdbSessionResetHardwareOperations.SanitizePackageName("com.shopee..vn").Should().BeEmpty();
        AdbSessionResetHardwareOperations.SanitizePackageName("com.shopee.vn").Should().Be("com.shopee.vn");

        var hw = new AdbSessionResetHardwareOperations(null!, null);
        hw.ResolvePackageApks("..").Should().BeEmpty();
    }

    [Fact]
    public async Task SessionReset_ChecksApkBeforeUninstall_And_CancelsCleanlyWithRollback()
    {
        const string serial = "RESET-CANC-01";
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
                Id = "p1", Name = "P1", Type = "ExternalSocks5", Host = "127.0.0.1", Port = 10801
            });
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id = "tpl-1", Name = "T1", IsApproved = true, TargetPackagesCsv = "com.shopee.vn", ForceReinstallApks = true
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial = serial, AssignedProxyId = "p1", ApprovedTemplateId = "tpl-1", LastKnownIp = "1.1.1.1"
            });
            await db.SaveChangesAsync();
        }

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "M", "B", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        actor.MarkBootstrapped();
        supervisor.Register(actor);

        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.Type.Returns(ProxyType.ExternalSocks5);
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(new IpRotationResult(true, "2.2.2.2", "1.1.1.1", "AS1", "VNPT", true, 15, "Asia/Ho_Chi_Minh"));

        // Reusing a loopback HTTP server only when called
        proxy.ConnectUpstreamAsync("ip-api.com", 80, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<Socket>(CreateIpApiSocket("2.2.2.2")));

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        var netCoord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks, supervisor, TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false, proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult("9.9.9.9"));

        // Part A: Missing APKs when ForceReinstallApks = true must fail BEFORE issuing pm uninstall!
        var hwMissingApk = new RecordingOps(hasApks: false);
        var orchMissing = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(), ks, supervisor, netCoord,
            proxyFactory, hwMissingApk, TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5, pcWanIpOverride: _ => Task.FromResult("9.9.9.9"));

        var resMissing = await orchMissing.ExecuteResetAsync(serial, new SessionResetRequest(TemplateId: "tpl-1"));
        resMissing.Success.Should().BeFalse();
        resMissing.FailedStep.Should().Be(3);
        hwMissingApk.Commands.Should().NotContain(c => c.Contains("pm uninstall", StringComparison.Ordinal));
        ks.GetState(serial).Should().Be(KillSwitchState.Active);

        // Reset Actor back to Idle for Part B
        actor.CompleteSessionReset(true, "1.1.1.1", 10);

        // Part B: Canceling during Step 5 (EnsureUsbTunnelAsync) must re-engage KillSwitch, mark Faulted, and clear SetSessionResetActive
        using var cts = new CancellationTokenSource();
        var hwCancelInStep5 = new RecordingOps(hasApks: true, cancelInTunnel: cts);
        var orchCancel = new DeviceSessionResetOrchestrator(
            sp.GetRequiredService<IServiceScopeFactory>(), ks, supervisor, netCoord,
            proxyFactory, hwCancelInStep5, TestLoggerFactory.Create<DeviceSessionResetOrchestrator>(),
            appLaunchVerifyDelayMs: 5, pcWanIpOverride: _ => Task.FromResult("9.9.9.9"));

        await FluentActions.Awaiting(() => orchCancel.ExecuteResetAsync(serial, new SessionResetRequest(TemplateId: "tpl-1"), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        ks.GetState(serial).Should().Be(KillSwitchState.Active);
        actor.State.Should().Be(DeviceLifecycleState.Faulted);
        netCoord.IsSessionResetActive(serial).Should().BeFalse();
    }

    [Fact]
    public async Task Orders_StatusMapper_CaptureTrackingGuard_And_T3FailureRollback()
    {
        // Status mapper fixes
        ShopeeStatusMapper.ClassifyStatus("Đơn hàng đã hoàn thành").Should().Be((ShopeeOrderStatus.ConfirmedCompleted, true));
        ShopeeStatusMapper.ClassifyStatus("Chưa hoàn thành").Should().Be((ShopeeOrderStatus.InTransit, false));
        ShopeeStatusMapper.ClassifyStatus("Sorting completed at SOC").Should().Be((ShopeeOrderStatus.InTransit, false));
        ShopeeStatusMapper.ClassifyStatus("Undelivered - customer absent").Should().Be((ShopeeOrderStatus.InTransit, false));
        ShopeeStatusMapper.ClassifyStatus("Giao không thành công - Sẽ giao lại").Should().Be((ShopeeOrderStatus.InTransit, false));
        ShopeeStatusMapper.ClassifyStatus("Giao không thành công - Đang chuyển hoàn").Should().Be((ShopeeOrderStatus.CancelledOrFailed, true));

        // 11-digit phone number must not match J&T tracking; 12-digit J&T still matches
        OrderCaptureCoordinator.IsCarrierTrackingNumber("84912345678").Should().BeFalse();
        OrderCaptureCoordinator.IsCarrierTrackingNumber("841234567890").Should().BeTrue();

        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var init = sp.CreateScope())
        {
            var db = init.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var cap = new OrderCaptureCoordinator(sp.GetRequiredService<IServiceScopeFactory>(), supervisor,
            TestLoggerFactory.Create<OrderCaptureCoordinator>());

        // Implicit tracking capture should not overwrite an already-tracked order
        await cap.ProcessClipboardAsync("SER-O1", "261126ORD00001");
        await cap.ProcessClipboardAsync("SER-O1", "SPXVN11111111");
        await cap.ProcessClipboardAsync("SER-O1", "SPXVN22222222");

        using (var chk = sp.CreateScope())
        {
            var db = chk.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var ord = await db.ShopeeOrders.FindAsync("261126ORD00001");
            ord!.TrackingNumber.Should().Be("SPXVN11111111");
        }

        // Failed webhook MUST NOT mark orders SyncedToT3 = true
        var failHttp = new HttpClient(new FailingHandler());
        var t3 = new OrderExportAndT3Service(sp.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(), null, failHttp);
        string today = VietnamTimeHelper.GetTodayDateKey();
        var t3Res = await t3.SendDailyReportToT3Async(today, webhookUrlOverride: "https://t3.invalid/hook",
            webhookSecretOverride: "strong-secret-for-test-only");
        t3Res.Success.Should().BeFalse();

        using (var chk2 = sp.CreateScope())
        {
            var db = chk2.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var ord = await db.ShopeeOrders.FindAsync("261126ORD00001");
            ord!.SyncedToT3.Should().BeFalse();
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
    }

    private static async Task<Socket> CreateIpApiSocket(string ip)
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var acc = l.AcceptSocketAsync();
        var c = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await c.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        var s = await acc;
        l.Stop();
        string json = $"{{\"status\":\"success\",\"countryCode\":\"VN\",\"timezone\":\"Asia/Ho_Chi_Minh\",\"isp\":\"VNPT\",\"org\":\"VNPT\",\"as\":\"AS45899\",\"hosting\":false,\"proxy\":false,\"query\":\"{ip}\"}}";
        _ = Task.Run(async () =>
        {
            using (s)
            {
                await using var st = new NetworkStream(s, false);
                byte[] buf = new byte[512];
                _ = await st.ReadAsync(buf);
                byte[] body = Encoding.UTF8.GetBytes(json);
                string hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                await st.WriteAsync(Encoding.ASCII.GetBytes(hdr));
                await st.WriteAsync(body);
                await st.FlushAsync();
            }
        });
        return c;
    }

    private sealed class RecordingOps(bool hasApks, CancellationTokenSource? cancelInTunnel = null) : ISessionResetHardwareOperations
    {
        public ConcurrentBag<string> Commands { get; } = [];

        public ValueTask<string> ExecuteShellAsync(string serial, string command, CancellationToken ct)
        {
            Commands.Add(command);
            if (command.Contains("pm install-create", StringComparison.Ordinal))
                return ValueTask.FromResult("Success: created install session [555111]\n");
            if (command.Contains("pm install-write", StringComparison.Ordinal) ||
                command.Contains("pm install-commit", StringComparison.Ordinal))
                return ValueTask.FromResult("Success\n");
            if (command.Contains("pm list packages -i", StringComparison.Ordinal))
                return ValueTask.FromResult("package:com.shopee.vn installer=com.android.vending\n");
            return ValueTask.FromResult(string.Empty);
        }

        public ValueTask PushFileAsync(string serial, string remotePath, byte[] data, string unixOctalMode, CancellationToken ct)
            => ValueTask.CompletedTask;

        public Task<bool> EnsureUsbTunnelAsync(string serial, CancellationToken ct)
        {
            if (cancelInTunnel is not null)
            {
                cancelInTunnel.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(true);
        }

        public IReadOnlyList<(string FileName, byte[] Bytes)> ResolvePackageApks(string packageName)
            => hasApks ? [("base.apk", [0x50, 0x4B, 0x03, 0x04])] : [];

        public Task<double?> MeasureFrameColorStdDevAsync(string serial, CancellationToken ct)
            => Task.FromResult<double?>(25.0);
    }
}
