// ===========================================================================
// BoxPhone.Tests.Hardening — secrets guard, reverse tunnel health, FFmpeg loading
// ===========================================================================
using BoxPhone.Server.Auth;
using BoxPhone.Tests.Helpers;
using BoxPhone.Android.Adb;
using BoxPhone.Android.Bootstrapping;
using BoxPhone.Android.Port;
using FFmpeg.AutoGen;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using BoxPhone.Android.Commands;

namespace BoxPhone.Tests.Hardening;

public sealed class SecretGuardTests
{
    private static string Random(int n) => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(n));

    [Fact]
    public void FreshRandomSecrets_AreAccepted()
        => SecretGuard.Validate(Random(48), "bp-" + Random(18)).Should().BeNull();

    [Theory]
    [InlineData("CHANGE_THIS_SECRET_KEY_MIN_32_CHARS!!", "bp-aaaaaaaaaaaaaaaaaaaa")]
    [InlineData("DEV_SECRET_KEY_DO_NOT_USE_IN_PROD_123456", "bp-aaaaaaaaaaaaaaaaaaaa")]
    [InlineData("SET_VIA_ENV_Jwt__Key_OR_LOCAL_FILE_MIN_32_CHARS", "bp-aaaaaaaaaaaaaaaaaaaa")]
    [InlineData("short", "bp-aaaaaaaaaaaaaaaaaaaa")]
    [InlineData(null, "bp-aaaaaaaaaaaaaaaaaaaa")]
    public void BadJwtKey_IsRejected(string? jwt, string api)
        => SecretGuard.Validate(jwt, api).Should().Contain("Jwt:Key");

    [Theory]
    [InlineData("admin")]
    [InlineData("dev-api-key-local")]
    [InlineData("SET_VIA_ENV_Auth__ApiKey_OR_LOCAL_FILE")]
    [InlineData("")]
    public void BadApiKey_IsRejected(string api)
        => SecretGuard.Validate(Random(48), api).Should().Contain("Auth:ApiKey");

    [Fact]
    public void EnsureSafe_ThrowsWithGuidance()
    {
        var act = () => SecretGuard.EnsureSafe("short", "admin");
        act.Should().Throw<InvalidOperationException>().WithMessage("*Refusing to start*");
    }

    [Fact]
    public void ExtraOperatorKeys_RejectWeakPlaceholderOrDuplicate()
    {
        string jwt   = Random(48);
        string admin = "bp-admin-" + Random(18);
        string op1   = "bp-op1-" + Random(18);

        SecretGuard.Validate(jwt, admin, extraOperatorApiKeys: [op1]).Should().BeNull();
        SecretGuard.Validate(jwt, admin, extraOperatorApiKeys: ["short"]).Should().Contain("Auth:Operators");
        SecretGuard.Validate(jwt, admin, extraOperatorApiKeys: ["CHANGE_THIS_OP_KEY_123456"]).Should().Contain("Auth:Operators");
        SecretGuard.Validate(jwt, admin, extraOperatorApiKeys: [admin]).Should().Contain("Auth:Operators");
        SecretGuard.Validate(jwt, admin, extraOperatorApiKeys: [op1, op1]).Should().Contain("Auth:Operators");
    }
}

public sealed class DeviceClockTests
{
    [Fact]
    public void SetTimeCommand_UsesUnixMilliseconds()
    {
        var t = new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero);
        ClockCommands.SetTime(t).Should().Be($"cmd alarm set-time {t.ToUnixTimeMilliseconds()}");
        ClockCommands.SetTime(t.ToOffset(TimeSpan.FromHours(7))).Should().Be(ClockCommands.SetTime(t));
    }
}

public sealed class ReverseTunnelHealthTests
{
    [Fact]
    public void ParseReverseList_ReadsAllMappings()
    {
        var list = ReverseTunnelHealth.ParseReverseList(
            "(reverse) tcp:10800 tcp:10801\n(reverse) tcp:1080 tcp:10801\n(reverse) localabstract:foo tcp:9\n");
        list.Should().Equal((10800, 10801), (1080, 10801));
    }

    [Fact]
    public void FindMissing_AllPresent_ReturnsEmpty()
        => ReverseTunnelHealth.FindMissing([(10800, 10801), (1080, 10801)], 10801).Should().BeEmpty();

    [Fact]
    public void FindMissing_AdbdWipedEverything_ReportsBothPorts()
        => ReverseTunnelHealth.FindMissing([], 10801).Should().BeEquivalentTo([10800, 1080]);

    [Fact]
    public void FindMissing_MappingPointsToWrongBridge_CountsAsMissing()
        => ReverseTunnelHealth.FindMissing([(10800, 10802), (1080, 10801)], 10801).Should().Equal(10800);

    [Fact]
    public void ParseReverseList_EmptyOrNull_IsEmpty()
    {
        ReverseTunnelHealth.ParseReverseList(null).Should().BeEmpty();
        ReverseTunnelHealth.ParseReverseList("").Should().BeEmpty();
    }
}

public sealed class FfmpegLoadingTests
{
    [Fact]
    public void ResolveFfmpegDirectory_PrefersEnvOverride_ThenToolsFolder()
    {
        string tmp = Directory.CreateTempSubdirectory("bpffmpeg").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(tmp, "avcodec-61.dll"), [0]);
            H264FrameDecoder.ResolveFfmpegDirectory(baseDir: Path.GetTempPath(), envOverride: tmp)
                .Should().Be(tmp);
        }
        finally { Directory.Delete(tmp, true); }
    }

    /// <summary>
    /// Needs the real FFmpeg 7.1.x DLLs in &lt;repo&gt;/tools/ffmpeg (gitignored). Without them the vision pipeline
    /// is in "stub mode", so the check is skipped (returns) on machines that have not downloaded them yet.
    /// </summary>
    [Fact]
    public void RealFfmpegLibraries_LoadAndMatchBindings()
    {
        string? dir = H264FrameDecoder.ResolveFfmpegDirectory();
        if (dir is null) return;

        H264FrameDecoder.EnsureFfmpegLibrariesLoaded(TestLoggerFactory.Create<H264FrameDecoder>(), "TEST");
        uint major = ffmpeg.avcodec_version() >> 16;
        major.Should().Be(61, "FFmpeg.AutoGen 7.1.1 binds libavcodec 61 (FFmpeg 7.1)");
    }
}

public sealed class StealthAndProductionHardeningTests
{
    [Fact]
    public void BuildStealthTProxyScript_IncludesClockSync_PlayPackages_RejectsAndRedirect()
    {
        string script = RootTProxyBootstrapper.BuildStealthTProxyScript(1795851000L, 10888, 10853);
        script.Should().Contain("date -u @1795851000");
        script.Should().Contain("settings put global http_proxy :0");
        script.Should().Contain("settings delete global global_http_proxy_host");
        script.Should().Contain("com.android.vending");
        script.Should().Contain("com.google.android.gms");
        script.Should().Contain("com.google.android.gsf");
        script.Should().Contain("com.android.providers.downloads");
        script.Should().Contain("icmp6-adm-prohibited");
        script.Should().Contain("--dport 443 -j REJECT --reject-with icmp-port-unreachable");
        script.Should().Contain("--dport 80 -j REJECT --reject-with icmp-port-unreachable");
        script.Should().Contain("REDIRECT --to-ports 10853");
        script.Should().Contain("REDIRECT --to-ports 10888");
    }

    [Fact]
    public void BuildDeepIdentityResetScript_PreservesGApps_RotatesBootIdAndAbxSsaid()
    {
        string script = DeviceSessionResetOrchestrator.BuildDeepIdentityResetScript(
            ["com.shopee.vn", "com.android.vending", "com.google.android.gms", "com.ss.android.ugc.trill", "com.custom.shopapp"],
            "abcdef0123456789",
            "11111111-2222-3333-4444-555555555555");

        script.Should().Contain("BP_ID_NO_ROOT");
        script.Should().Contain("BP_SSAID_ABX_TOOL_MISSING");
        script.Should().Contain("/proc/sys/kernel/random/boot_id");
        script.Should().Contain("mount --bind /data/local/tmp/.bp_boot_id /proc/sys/kernel/random/boot_id");
        script.Should().Contain("settings_ssaid.xml");
        script.Should().Contain("abx2xml");
        script.Should().Contain("xml2abx");
        script.Should().Contain("com.shopee.vn");
        script.Should().Contain("com\\.custom\\.shopapp");
        script.Should().NotContain("input tap 400 305");
        script.Should().NotContain("input tap 887 1324");
        script.Should().NotContain("pm clear com.android.vending");
        script.Should().NotContain("pm clear com.google.android.gms");
    }

    [Fact]
    public void NetworkLinkPolicy_BlocksVpnFallbackForShopeeAndTikTok()
    {
        NetworkLinkPolicy.IsProtectedTargetApp("com.shopee.vn").Should().BeTrue();
        NetworkLinkPolicy.IsProtectedTargetApp("com.ss.android.ugc.trill").Should().BeTrue();
        NetworkLinkPolicy.AllowVpnFallbackForDevice(true, "com.shopee.vn").Should().BeFalse();
        NetworkLinkPolicy.AllowVpnFallbackForDevice(true, null).Should().BeFalse();
        NetworkLinkPolicy.AllowVpnFallbackForDevice(true, "").Should().BeFalse();
        NetworkLinkPolicy.AllowVpnFallbackForDevice(true, "com.android.settings").Should().BeTrue();
        NetworkLinkPolicy.AllowVpnFallbackForDevice(false, "com.android.settings").Should().BeFalse();
    }

    [Fact]
    public async Task ScrcpyServerManager_UsesRandomizedHwComposerJarPath()
    {
        await using var adb = new AdbSmartSocketClient(TestLoggerFactory.Create<AdbSmartSocketClient>(), "127.0.0.1", 5037);
        var mgr = new ScrcpyServerManager(TestLoggerFactory.Create<ScrcpyServerManager>(), adb, "SER-X");
        mgr.RemoteJarPath.Should().StartWith("/data/local/tmp/.hw_composer_");
        mgr.RemoteJarPath.Should().EndWith(".jar");
        mgr.RemoteJarPath.Should().NotContain("scrcpy-server");
    }

    [Fact]
    public void ScrcpyControlSocket_SamplesVariableHumanTouchPressure()
    {
        using var sock = new ScrcpyControlSocket(null, new MemoryStream(), TestLoggerFactory.Create<ScrcpyControlSocket>(), "SER-P");
        var downs = Enumerable.Range(0, 40).Select(_ => sock.NextTouchPressureFloat(TouchPhase.Begin)).ToList();
        downs.Should().OnlyContain(p => p >= 0.42f && p <= 0.68f);
        downs.Distinct().Count().Should().BeGreaterThan(5);
        downs.Should().NotContain(1.0f);

        float move = sock.NextTouchPressureFloat(TouchPhase.Move);
        move.Should().BeInRange(0.39f, 0.71f);
        sock.NextTouchPressureFloat(TouchPhase.End).Should().Be(0f);
    }

    [Fact]
    public void H264FrameDecoder_ShouldDecodeNalPacket_EnforcesPolicies()
    {
        var ch = Channel.CreateUnbounded<H264NalUnit>();
        var dec = new H264FrameDecoder(TestLoggerFactory.Create<H264FrameDecoder>(), ch, "SER-V");
        byte[] sps = [0x00, 0x00, 0x00, 0x01, 0x67, 0x64];
        byte[] idr = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88];
        byte[] pfr = [0x00, 0x00, 0x00, 0x01, 0x41, 0x9A];

        long tick = 0;
        dec.ShouldDecodeNalPacket(pfr, VideoDecodePolicy.Paused, ref tick).Should().BeFalse();
        dec.ShouldDecodeNalPacket(pfr, VideoDecodePolicy.FullRealtime, ref tick).Should().BeTrue();
        dec.ShouldDecodeNalPacket(sps, VideoDecodePolicy.KeyframeThrottled, ref tick).Should().BeTrue();
        dec.ShouldDecodeNalPacket(pfr, VideoDecodePolicy.KeyframeThrottled, ref tick).Should().BeFalse();
        dec.ShouldDecodeNalPacket(idr, VideoDecodePolicy.KeyframeThrottled, ref tick).Should().BeTrue();
        dec.ShouldDecodeNalPacket(idr, VideoDecodePolicy.KeyframeThrottled, ref tick).Should().BeFalse();
    }

    [Fact]
    public async Task PaddleOcrOnnxEngine_WithoutModelFile_EntersStubModeSafely()
    {
        await using var ocr = new PaddleOcrOnnxEngine(TestLoggerFactory.Create<PaddleOcrOnnxEngine>(), "models/nonexistent.onnx");
        await ocr.InitializeAsync();
        ocr.IsStubMode.Should().BeTrue();

        using var mat = new Mat(100, 200, MatType.CV_8UC3, new Scalar(255, 255, 255));
        var res = ocr.RecognizeText(mat, new Rect(10, 10, 80, 30));
        res.Text.Should().BeEmpty();
    }

    [Fact]
    public void DynamicDeviceUpstreamProxy_PinLease_TracksRefCount()
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        using var sp = sc.BuildServiceProvider();
        var proxy = new DynamicDeviceUpstreamProxy(
            "SER-PIN",
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        proxy.IsPinned.Should().BeFalse();
        var pin1 = proxy.PinForCriticalWorkflow();
        var pin2 = proxy.PinForCriticalWorkflow();
        proxy.IsPinned.Should().BeTrue();
        pin1.Dispose();
        pin1.Dispose(); // idempotent double-dispose must NOT decrement twice
        proxy.IsPinned.Should().BeTrue();
        pin2.Dispose();
        proxy.IsPinned.Should().BeFalse();
    }

    [Fact]
    public void WsTicketStore_IssuesSingleUseTicketsWithTtl()
    {
        var t0 = DateTimeOffset.UtcNow;
        string ticket = WsTicketStore.IssueTicket(TimeSpan.FromSeconds(30), t0);
        ticket.Should().NotBeNullOrWhiteSpace();

        WsTicketStore.TryConsumeTicket(ticket, t0.AddSeconds(10)).Should().BeTrue();
        WsTicketStore.TryConsumeTicket(ticket, t0.AddSeconds(11)).Should().BeFalse("ticket is single-use");

        string expired = WsTicketStore.IssueTicket(TimeSpan.FromSeconds(30), t0);
        WsTicketStore.TryConsumeTicket(expired, t0.AddSeconds(31)).Should().BeFalse("expired ticket must be rejected");
    }

    [Fact]
    public void VpnApkBootstrapper_IsVpnTunnelHealthy_ValidatesAllCapabilitiesAndUnderlyingNet()
    {
        const string healthy = """
            BP_TUN_V6_READY
            CFG:106
            25: tun0: <POINTOPOINT,UP,LOWER_UP> mtu 8500
                inet 198.18.0.1/32 scope global tun0
            RULE:13000: from all uidrange 0-10288 lookup tun0
            NetworkAgentInfo [VPN () - 129]
              type: VPN[], state: CONNECTED/CONNECTED, reason: (unspecified)
              Capabilities: [ Transports: VPN Capabilities: NOT_METERED&INTERNET&NOT_RESTRICTED&TRUSTED&VALIDATED ]
            NetworkAgentInfo [TEST_NETWORK () - 106]
              type: TEST_NETWORK[], state: CONNECTED/CONNECTED, network{106}
            """;

#pragma warning disable CS0618
        VpnApkBootstrapper.IsVpnTunnelHealthy(healthy).Should().BeTrue();
        VpnApkBootstrapper.IsVpnTunnelHealthy(healthy.Replace("NOT_METERED&", "")).Should().BeFalse();
        VpnApkBootstrapper.IsVpnTunnelHealthy(healthy.Replace("RULE:13000:", "")).Should().BeFalse();
        VpnApkBootstrapper.IsVpnTunnelHealthy(healthy.Replace("CFG:106", "CFG:999")).Should().BeFalse();
        VpnApkBootstrapper.IsVpnTunnelHealthy(healthy + "\ninet6 fc00::1/128").Should().BeFalse();
        string cleanupTnCmd = VpnApkBootstrapper.BuildCleanupUnmeteredTestNetCommand();
        cleanupTnCmd.Should().StartWith("rm -f /data/local/tmp/bp_tn.log;");
        cleanupTnCmd.Should().Contain("[ \"$pid\" = \"$$\" ] && continue");
        string startTnCmd = VpnApkBootstrapper.BuildStartUnmeteredTestNetCommand("/data/local/tmp/.bp_unmetered_net.jar");
        startTnCmd.Should().Contain("setsid app_process / bp.UnmeteredNet");
#pragma warning restore CS0618

        AppCommands.SafeClearUserApps.Should().NotContain("am kill-all");
        AppCommands.SafeClearUserApps.Should().Contain("hev.sockstun");
        AppCommands.SafeClearUserApps.Should().Contain("com.google.*");
    }
}
