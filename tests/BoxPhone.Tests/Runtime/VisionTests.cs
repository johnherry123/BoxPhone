// ===========================================================================
// BoxPhone.Tests.Runtime — OnnxInferenceEngine & CaptchaDetector Tests
// ===========================================================================
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Runtime;

public sealed class OnnxInferenceEngineTests
{
    // -----------------------------------------------------------------------
    // InitializeAsync — stub mode (model file not found)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task InitializeAsync_StubMode_DoesNotThrow()
    {
        var engine = new OnnxInferenceEngine(
            TestLoggerFactory.Create<OnnxInferenceEngine>(),
            modelPath: "non_existent_model.onnx"); // doesn't exist → stub mode

        Func<Task> act = () => engine.InitializeAsync();
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task DetectAsync_StubMode_ReturnsEmptyList()
    {
        var engine = new OnnxInferenceEngine(
            TestLoggerFactory.Create<OnnxInferenceEngine>(),
            modelPath: "non_existent.onnx");

        await engine.InitializeAsync();

        var frame = NalTestHelper.MakeKeyFrame();
        var result = await engine.DetectAsync(frame, new[] { "button", "text" });

        result.Should().NotBeNull();
        result.Should().BeEmpty("stub engine returns no detections");
    }

    [Fact]
    public async Task IsCaptchaFrame_StubMode_ReturnsFalse()
    {
        var engine = new OnnxInferenceEngine(
            TestLoggerFactory.Create<OnnxInferenceEngine>(),
            modelPath: "non_existent.onnx");

        await engine.InitializeAsync();

        var frame = NalTestHelper.MakeKeyFrame();
        engine.IsCaptchaFrame(frame).Should().BeFalse("stub mode always returns false");
    }

    [Fact]
    public async Task DetectErrorCode_StubMode_ReturnsNone()
    {
        var engine = new OnnxInferenceEngine(
            TestLoggerFactory.Create<OnnxInferenceEngine>(),
            modelPath: "non_existent.onnx");

        await engine.InitializeAsync();

        var frame = NalTestHelper.MakeKeyFrame();
        engine.DetectErrorCode(frame).Should().Be(AppErrorCode.None, "stub mode returns None");
    }

    [Fact]
    public async Task DisposeAsync_DoesNotThrow()
    {
        var engine = new OnnxInferenceEngine(
            TestLoggerFactory.Create<OnnxInferenceEngine>());

        Func<Task> act = async () => await engine.DisposeAsync();
        await act.Should().NotThrowAsync();
    }
}

public sealed class CaptchaDetectorTests
{
    private readonly CaptchaDetector _sut = new();

    // -----------------------------------------------------------------------
    // ContainsCaptchaText — known patterns
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("Please verify you are human")]
    [InlineData("Complete the puzzle to continue")]
    [InlineData("Slide to verify your identity")]
    [InlineData("Error code F00 detected")]
    [InlineData("Error code F01 detected")]
    [InlineData("Account error D01")]
    [InlineData("Error M01")]
    [InlineData("Error M02")]
    public void ContainsCaptchaText_KnownPatterns_ReturnsTrue(string text)
    {
        _sut.ContainsCaptchaText(text).Should().BeTrue(
            $"'{text}' contains a known captcha/error pattern");
    }

    [Theory]
    [InlineData("Welcome to Shopee!")]
    [InlineData("Your order has been placed")]
    [InlineData("Flash sale starting soon")]
    [InlineData("")]
    [InlineData("   ")]
    public void ContainsCaptchaText_NormalText_ReturnsFalse(string text)
    {
        _sut.ContainsCaptchaText(text).Should().BeFalse(
            $"'{text}' is normal text, not a captcha pattern");
    }

    [Theory]
    [InlineData("VERIFY YOU ARE HUMAN")]      // uppercase
    [InlineData("verify you are human")]      // lowercase
    [InlineData("Verify You Are Human")]      // title case
    public void ContainsCaptchaText_IsCaseInsensitive(string text)
    {
        _sut.ContainsCaptchaText(text).Should().BeTrue("pattern matching is case-insensitive");
    }

    [Fact]
    public void ContainsCaptchaText_NullText_ReturnsFalse()
    {
        _sut.ContainsCaptchaText(null!).Should().BeFalse();
    }

    // -----------------------------------------------------------------------
    // ContainsShopeeErrorCode
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("Error F00: System busy")]
    [InlineData("Error F01: Please try again")]
    [InlineData("Error D01")]
    [InlineData("M01 account suspended")]
    [InlineData("M02 error occurred")]
    public void ContainsShopeeErrorCode_KnownCodes_ReturnsTrue(string text)
    {
        _sut.ContainsShopeeErrorCode(text).Should().BeTrue();
    }

    [Theory]
    [InlineData("Product added to cart")]
    [InlineData("Checkout successful")]
    [InlineData("")]
    public void ContainsShopeeErrorCode_NormalText_ReturnsFalse(string text)
    {
        _sut.ContainsShopeeErrorCode(text).Should().BeFalse();
    }
}
