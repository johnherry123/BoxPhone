// ===========================================================================
// BoxPhone.Runtime.Vision — ONNX Inference Engine (Stub Implementation)
// Real implementation loads YOLOv8/MobileNet ONNX via Microsoft.ML.OnnxRuntime
// ===========================================================================
namespace BoxPhone.Runtime.Vision;

/// <summary>
/// Stub ONNX inference engine implementing IVisionEngine.
/// Real implementation loads a YOLOv8/MobileNet model and runs DirectML-accelerated inference.
/// </summary>
public sealed class OnnxInferenceEngine : IVisionEngine
{
    private readonly ILogger<OnnxInferenceEngine> _log;
    private readonly string                        _modelPath;
    private          bool                          _modelLoaded;

    public OnnxInferenceEngine(ILogger<OnnxInferenceEngine> log, string modelPath = "models/yolov8n.onnx")
    {
        _log       = log;
        _modelPath = modelPath;
    }

    /// <summary>Warm-up: load model file (or mark as stub if file not found).</summary>
    public Task InitializeAsync(CancellationToken ct = default)
    {
        if (File.Exists(_modelPath))
        {
            _log.LogInformation("ONNX model loaded from {Path}", _modelPath);
            _modelLoaded = true;
        }
        else
        {
            _log.LogWarning("ONNX model not found at {Path}. Running in stub mode (no inference).", _modelPath);
            _modelLoaded = false;
        }
        return Task.CompletedTask;
    }

    // ---- IVisionEngine implementation --------------------------------------

    /// <summary>
    /// Runs object detection on a decoded H.264 frame.
    /// Returns empty list in stub mode; real implementation returns YOLO bounding boxes.
    /// </summary>
    public ValueTask<IReadOnlyList<DetectionResult>> DetectAsync(
        H264NalUnit frame, string[] classFilter, CancellationToken ct = default)
    {
        if (!_modelLoaded)
            return ValueTask.FromResult<IReadOnlyList<DetectionResult>>(Array.Empty<DetectionResult>());

        // TODO: Real implementation:
        // 1. Decode H264NalUnit to RGB pixel buffer via OpenCvSharp
        // 2. Resize to model input size (e.g. 640×640)
        // 3. Normalize pixel values to [0,1]
        // 4. Run InferenceSession.Run(input)
        // 5. Parse YOLO output tensors into DetectionResult list
        // 6. Filter by classFilter
        return ValueTask.FromResult<IReadOnlyList<DetectionResult>>(Array.Empty<DetectionResult>());
    }

    /// <summary>
    /// Checks if the given frame contains a captcha challenge element.
    /// Stub always returns false; real impl checks class labels from ONNX output.
    /// </summary>
    public bool IsCaptchaFrame(H264NalUnit frame)
    {
        // Stub: always false
        return false;
    }

    /// <summary>
    /// Detects Shopee/TikTok error codes from a decoded frame via OCR + pattern matching.
    /// Stub always returns None.
    /// </summary>
    public AppErrorCode DetectErrorCode(H264NalUnit frame)
    {
        // Stub: always None
        return AppErrorCode.None;
    }

    public ValueTask DisposeAsync()
    {
        // Release ONNX session resources in real implementation
        return ValueTask.CompletedTask;
    }
}

/// <summary>Captcha template matcher — heuristic complement to ONNX inference.</summary>
public sealed class CaptchaDetector
{
    // Shopee/TikTok error patterns that require immediate circuit-breaker trip
    private static readonly HashSet<string> KnownErrorTexts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "F01", "D01", "M01", "M02",
            "verify you are human",
            "complete the puzzle",
            "slide to verify"
        };

    /// <summary>
    /// Returns true if any known captcha/error pattern is found in OCR text.
    /// In production this is fed from a lightweight OCR pass on the frame.
    /// </summary>
    public bool ContainsCaptchaText(string? ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText)) return false;
        foreach (var pattern in KnownErrorTexts)
            if (ocrText.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Checks for known Shopee/TikTok error codes in OCR output.</summary>
    public bool ContainsShopeeErrorCode(string? ocrText) =>
        !string.IsNullOrWhiteSpace(ocrText) &&
        (ocrText.Contains("F01") || ocrText.Contains("D01") ||
         ocrText.Contains("M01") || ocrText.Contains("M02"));
}
