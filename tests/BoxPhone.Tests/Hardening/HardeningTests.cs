// ===========================================================================
// BoxPhone.Tests.Hardening — secrets guard, reverse tunnel health, FFmpeg loading
// ===========================================================================
using BoxPhone.Runtime.Vision;
using BoxPhone.Server.Auth;
using BoxPhone.Tests.Helpers;
using BoxPhone.Transport.Port;
using FFmpeg.AutoGen;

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
