using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>Engine suy luận ONNX nhận diện phần tử UI và captcha.</summary>
public interface IVisionEngine : IAsyncDisposable
{
    ValueTask<IReadOnlyList<DetectionResult>> DetectAsync(
        H264NalUnit frame, string[] classFilter, CancellationToken ct = default);

    bool         IsCaptchaFrame(H264NalUnit frame);
    AppErrorCode DetectErrorCode(H264NalUnit frame);
}
