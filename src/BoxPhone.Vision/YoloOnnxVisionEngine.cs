// ===========================================================================
// BoxPhone.Vision — YoloOnnxVisionEngine
//
// Production YOLO v8n / v8s ONNX inference engine với:
//   • DML (DirectML GPU) → CPU fallback.
//   • Shared singleton InferenceSession cho toàn bộ dàn N thiết bị.
//   • Letterbox preprocessing 640×640 (giữ AR, pad xám 114).
//   • NMS (Non-Maximum Suppression) hậu xử lý.
//   • CaptchaCircuitBreaker kiểm tra sau mỗi inference.
//
// Khi model file không tìm thấy → stub mode (trả về empty, không throw).
// ===========================================================================
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BoxPhone.Vision;

// =============================================================================
// Detection record
// =============================================================================

/// <summary>Kết quả phát hiện từ YOLO inference.</summary>
public sealed record UiDetection(
    int        ClassId,
    string     Label,
    float      Confidence,
    Rect       OriginalPixelRect   // Tọa độ pixel trên ảnh gốc (trước letterbox)
);

// =============================================================================
// YoloOnnxVisionEngine — implements IVisionEngine + thêm API YOLOv8
// =============================================================================

public sealed class YoloOnnxVisionEngine : IVisionEngine
{
    private readonly ILogger<YoloOnnxVisionEngine> _log;
    private readonly string                        _modelPath;

    // Shared session — thread-safe per OnnxRuntime docs; protected against DisposeAsync race
    private readonly ReaderWriterLockSlim _sessionLock = new();
    private InferenceSession?              _session;
    private string[]                       _classNames = [];
    private bool                           _stubMode;
    private int                            _disposed;

    public bool IsStubMode => _stubMode || _session is null || !File.Exists(_modelPath);

    // YOLO input size
    private const int   InputW          = 640;
    private const int   InputH          = 640;
    private const int   PadValue        = 114;
    private const float ConfThreshold   = 0.45f;
    private const float NmsIouThreshold = 0.45f;

    // Captcha / error class names (must match model training labels)
    private static readonly HashSet<string> DangerousClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "captcha_slider", "captcha_puzzle", "captcha_rotate",
        "shopee_error_f00", "shopee_error_f01", "shopee_error_d01",
        "shopee_error_m01", "shopee_error_m02",
        "account_restricted", "login_blocked"
    };

    public YoloOnnxVisionEngine(
        ILogger<YoloOnnxVisionEngine> log,
        string modelPath = "models/yolov8n_ui.onnx",
        string[]? classNames = null)
    {
        _log        = log;
        _modelPath  = modelPath;
        _classNames = classNames ?? DefaultClassNames();
    }

    // -------------------------------------------------------------------------
    // Initialization
    // -------------------------------------------------------------------------

    public Task InitializeAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_modelPath))
        {
            _log.LogWarning("YOLO model not found at {Path}. Stub mode active.", _modelPath);
            _stubMode = true;
            return Task.CompletedTask;
        }

        try
        {
            using var dmlOpts = new SessionOptions();
            try
            {
                dmlOpts.AppendExecutionProvider_DML(0);
                dmlOpts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                dmlOpts.EnableMemoryPattern    = false; // DirectML requires EnableMemoryPattern = false
                _session = new InferenceSession(_modelPath, dmlOpts);
                _log.LogInformation("YOLO model loaded with DirectML GPU: {Path}", _modelPath);
                return Task.CompletedTask;
            }
            catch (Exception dmlEx)
            {
                _log.LogWarning(dmlEx, "DirectML unavailable/failed — falling back to CPU.");
            }

            using var cpuOpts = new SessionOptions();
            cpuOpts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            cpuOpts.EnableMemoryPattern    = true;
            _session = new InferenceSession(_modelPath, cpuOpts);
            _log.LogInformation("YOLO model loaded with CPU EP: {Path}", _modelPath);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to load ONNX model at {Path}. Stub mode.", _modelPath);
            _stubMode = true;
        }

        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // IVisionEngine implementation
    // -------------------------------------------------------------------------

    public async ValueTask<IReadOnlyList<DetectionResult>> DetectAsync(
        H264NalUnit frame, string[] classFilter, CancellationToken ct = default)
    {
        if (_stubMode || Volatile.Read(ref _disposed) != 0)
            return Array.Empty<DetectionResult>();

        // Decode NAL bytes to Mat
        using var mat = NalToMat(frame);
        if (mat is null || mat.Empty()) return Array.Empty<DetectionResult>();

        int origW = mat.Width;
        int origH = mat.Height;

        DenseTensor<float> tensor;
        var lb = Letterbox(mat, InputW, InputH);
        try { tensor = MatToTensor(lb.Letterboxed); }
        finally { lb.Letterboxed.Dispose(); }

        float scaleX  = lb.ScaleX;
        float scaleY  = lb.ScaleY;
        int   padLeft = lb.PadLeft;
        int   padTop  = lb.PadTop;

        // Run inference under read lock so DisposeAsync waits for in-flight inference
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = await Task.Run(() =>
        {
            _sessionLock.EnterReadLock();
            try
            {
                var session = _session;
                if (session is null || Volatile.Read(ref _disposed) != 0)
                    return null!;
                string inputName = session.InputMetadata.Keys.First();
                var    inputList = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
                return session.Run(inputList);
            }
            finally
            {
                _sessionLock.ExitReadLock();
            }
        }, ct);

        if (outputs is null) return Array.Empty<DetectionResult>();

        using (outputs)
        {
            // Parse YOLOv8 output: shape [1, numClasses+4, numBoxes] or [1, numBoxes, numClasses+4]
            var raw        = outputs.First().AsTensor<float>();
            var detections = ParseYoloOutput(raw, origW, origH, scaleX, scaleY, padLeft, padTop);

            // Filter by classFilter
            return detections
                .Where(d => classFilter.Length == 0 ||
                            classFilter.Contains(d.Label, StringComparer.OrdinalIgnoreCase))
                .Select(d => new DetectionResult(d.Label, d.Confidence,
                    new RectangleF(
                        (float)d.OriginalPixelRect.X / origW,
                        (float)d.OriginalPixelRect.Y / origH,
                        (float)d.OriginalPixelRect.Width  / origW,
                        (float)d.OriginalPixelRect.Height / origH)))
                .ToList();
        }
    }

    public bool IsCaptchaFrame(H264NalUnit frame)
    {
        if (_stubMode || Volatile.Read(ref _disposed) != 0) return false;

        using var mat = NalToMat(frame);
        if (mat is null || mat.Empty()) return false;

        // Quick pass: run synchronously on small resized frame for speed
        using var small = new Mat();
        Cv2.Resize(mat, small, new OpenCvSharp.Size(320, 320));
        var lb = Letterbox(small, InputW, InputH);
        DenseTensor<float> tensor;
        try { tensor = MatToTensor(lb.Letterboxed); }
        finally { lb.Letterboxed.Dispose(); }

        _sessionLock.EnterReadLock();
        try
        {
            var session = _session;
            if (session is null || Volatile.Read(ref _disposed) != 0) return false;

            string inputName = session.InputMetadata.Keys.First();
            var    inputList = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
            using  var outs  = session.Run(inputList);
            var    raw       = outs.First().AsTensor<float>();
            var    dets      = ParseYoloOutput(raw, small.Width, small.Height, lb.ScaleX, lb.ScaleY, lb.PadLeft, lb.PadTop);

            return dets.Any(d =>
                DangerousClasses.Contains(d.Label) &&
                d.Confidence >= 0.55f);
        }
        finally
        {
            _sessionLock.ExitReadLock();
        }
    }

    public AppErrorCode DetectErrorCode(H264NalUnit frame)
    {
        if (_stubMode || Volatile.Read(ref _disposed) != 0) return AppErrorCode.None;

        // Run detection and map dangerous class to AppErrorCode
        using var mat = NalToMat(frame);
        if (mat is null || mat.Empty()) return AppErrorCode.None;

        var lb = Letterbox(mat, InputW, InputH);
        DenseTensor<float> tensor;
        try { tensor = MatToTensor(lb.Letterboxed); }
        finally { lb.Letterboxed.Dispose(); }

        IReadOnlyList<UiDetection> dets;
        _sessionLock.EnterReadLock();
        try
        {
            var session = _session;
            if (session is null || Volatile.Read(ref _disposed) != 0) return AppErrorCode.None;

            string inputName = session.InputMetadata.Keys.First();
            var    inputList = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
            using  var outs  = session.Run(inputList);
            var    raw       = outs.First().AsTensor<float>();
            dets = ParseYoloOutput(raw, mat.Width, mat.Height, lb.ScaleX, lb.ScaleY, lb.PadLeft, lb.PadTop);
        }
        finally
        {
            _sessionLock.ExitReadLock();
        }

        return SelectErrorCode(dets);
    }

    internal static AppErrorCode SelectErrorCode(IEnumerable<UiDetection> detections)
    {
        foreach (var d in detections.OrderByDescending(x => x.Confidence))
        {
            if (d.Confidence < 0.55f) continue;
            switch (d.Label.ToUpperInvariant())
            {
                case "SHOPEE_ERROR_F00": return AppErrorCode.F00;
                case "SHOPEE_ERROR_F01": return AppErrorCode.F01;
                case "SHOPEE_ERROR_D01": return AppErrorCode.D01;
                case "SHOPEE_ERROR_M01": return AppErrorCode.M01;
                case "SHOPEE_ERROR_M02": return AppErrorCode.M02;
                case "CAPTCHA_SLIDER":
                case "CAPTCHA_PUZZLE":
                case "CAPTCHA_ROTATE":
                    return AppErrorCode.Unknown; // captcha not an error code
                default:
                    continue; // ignore benign UI elements with higher confidence
            }
        }

        return AppErrorCode.None;
    }

    // -------------------------------------------------------------------------
    // Public YOLO-specific API (bypasses IVisionEngine)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Full YOLO detection returning UiDetection records (richer than DetectionResult).
    /// Used by DeviceActor workflow engine.
    /// </summary>
    public async ValueTask<IReadOnlyList<UiDetection>> DetectUiAsync(
        Mat frame, CancellationToken ct = default)
    {
        if (_stubMode || Volatile.Read(ref _disposed) != 0) return [];

        int origW = frame.Width;
        int origH = frame.Height;

        var lb = Letterbox(frame, InputW, InputH);
        DenseTensor<float> tensor;
        try { tensor = MatToTensor(lb.Letterboxed); }
        finally { lb.Letterboxed.Dispose(); }

        return await Task.Run<IReadOnlyList<UiDetection>>(() =>
        {
            _sessionLock.EnterReadLock();
            try
            {
                var session = _session;
                if (session is null || Volatile.Read(ref _disposed) != 0) return [];
                string inputName = session.InputMetadata.Keys.First();
                var    inputList = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
                using var outs   = session.Run(inputList);
                var raw          = outs.First().AsTensor<float>();
                return ParseYoloOutput(raw, origW, origH, lb.ScaleX, lb.ScaleY, lb.PadLeft, lb.PadTop);
            }
            finally
            {
                _sessionLock.ExitReadLock();
            }
        }, ct);
    }

    // -------------------------------------------------------------------------
    // Image preprocessing
    // -------------------------------------------------------------------------

    private static Mat? NalToMat(H264NalUnit nal)
    {
        // NAL unit data is raw H.264 bytes — in production these arrive pre-decoded
        // by H264FrameDecoder as BGR Mat. Here we receive the H264NalUnit which
        // contains the raw bytes; we return null in pure-nal mode (caller must
        // provide decoded Mat via DetectUiAsync directly).
        // For tests/stub-mode where caller passes NalUnit, return null gracefully.
        if (nal.Data.IsEmpty) return null;

        // Try imdecode (for JPEG/PNG embedded in NalUnit.Data — test mode only)
        try
        {
            byte[] data = nal.Data.ToArray();
            var mat = Cv2.ImDecode(data, ImreadModes.Color);
            if (mat is null || mat.Empty())
            {
                mat?.Dispose();
                return null;
            }
            return mat;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Letterbox resize to (targetW, targetH) giữ nguyên aspect ratio,
    /// padding màu xám 114 ở viền.
    /// </summary>
    private static (Mat Letterboxed, float ScaleX, float ScaleY, int PadLeft, int PadTop)
        Letterbox(Mat src, int targetW, int targetH)
    {
        float scaleX = (float)targetW / Math.Max(1, src.Width);
        float scaleY = (float)targetH / Math.Max(1, src.Height);
        float scale  = Math.Min(scaleX, scaleY);

        int newW = Math.Clamp((int)Math.Round(src.Width  * scale), 1, targetW);
        int newH = Math.Clamp((int)Math.Round(src.Height * scale), 1, targetH);

        using var resized = new Mat();
        Cv2.Resize(src, resized, new OpenCvSharp.Size(newW, newH),
                   interpolation: InterpolationFlags.Linear);

        int padLeft  = (targetW - newW) / 2;
        int padTop   = (targetH - newH) / 2;
        int padRight = targetW - newW - padLeft;
        int padBot   = targetH - newH - padTop;

        var lb = new Mat();
        Cv2.CopyMakeBorder(resized, lb, padTop, padBot, padLeft, padRight,
                           BorderTypes.Constant, new Scalar(PadValue, PadValue, PadValue));

        return (lb, scale, scale, padLeft, padTop);
    }

    /// <summary>
    /// Chuyển Mat BGR 8UC3 → DenseTensor float32 NCHW [1, 3, H, W] chuẩn hóa [0..1].
    /// </summary>
    private static DenseTensor<float> MatToTensor(Mat bgrMat)
    {
        // Convert BGR → RGB
        using var rgb = new Mat();
        Cv2.CvtColor(bgrMat, rgb, ColorConversionCodes.BGR2RGB);

        int h = rgb.Height, w = rgb.Width;
        var tensor = new DenseTensor<float>([1, 3, h, w]);
        int stride = (int)rgb.Step();

        unsafe
        {
            byte* src = (byte*)rgb.DataPointer;
            for (int row = 0; row < h; row++)
            for (int col = 0; col < w; col++)
            {
                byte* px = src + row * stride + col * 3;
                tensor[0, 0, row, col] = px[0] / 255f;  // R
                tensor[0, 1, row, col] = px[1] / 255f;  // G
                tensor[0, 2, row, col] = px[2] / 255f;  // B
            }
        }

        return tensor;
    }

    // -------------------------------------------------------------------------
    // YOLO v8 output parsing
    // -------------------------------------------------------------------------

    /// <summary>
    /// Parse YOLOv8 output tensor.
    /// YOLOv8 exports: [1, 4+numClasses, numAnchors] (transposed vs v5).
    /// </summary>
    private List<UiDetection> ParseYoloOutput(
        Tensor<float> raw,
        int origW, int origH,
        float scaleX, float scaleY,
        int padLeft, int padTop)
    {
        // Shape: [1, 4+NC, NA] where NA = number of anchors
        // Dimensions is a ReadOnlySpan<int>-like — use Rank and GetLength()
        int rank       = raw.Rank;
        int numAnchors = raw.Dimensions[rank - 1];
        int numAttrs   = raw.Dimensions[rank - 2];
        int numClasses = numAttrs - 4;
        if (numClasses <= 0) return [];

        var candidates = new List<(Rect Box, float Conf, int ClassId)>();

        for (int ai = 0; ai < numAnchors; ai++)
        {
            // cx, cy, w, h in letterbox coords
            float cx = raw[0, 0, ai];
            float cy = raw[0, 1, ai];
            float bw = raw[0, 2, ai];
            float bh = raw[0, 3, ai];

            // Find best class
            float maxConf   = 0;
            int   bestClass = 0;
            for (int ci = 0; ci < numClasses; ci++)
            {
                float c = raw[0, 4 + ci, ai];
                if (c > maxConf) { maxConf = c; bestClass = ci; }
            }

            if (maxConf < ConfThreshold) continue;

            // Convert from letterbox to original pixel coords
            float x1 = (cx - bw / 2 - padLeft) / scaleX;
            float y1 = (cy - bh / 2 - padTop)  / scaleY;
            float x2 = (cx + bw / 2 - padLeft) / scaleX;
            float y2 = (cy + bh / 2 - padTop)  / scaleY;

            x1 = Math.Clamp(x1, 0, origW - 1);
            y1 = Math.Clamp(y1, 0, origH - 1);
            x2 = Math.Clamp(x2, x1, origW);
            y2 = Math.Clamp(y2, y1, origH);

            var box = new Rect((int)x1, (int)y1, (int)(x2 - x1), (int)(y2 - y1));
            if (box.Width < 2 || box.Height < 2) continue;

            candidates.Add((box, maxConf, bestClass));
        }

        // NMS per class
        var results = new List<UiDetection>();
        foreach (var classGroup in candidates.GroupBy(c => c.ClassId))
        {
            var sorted = classGroup.OrderByDescending(c => c.Conf).ToList();
            var kept   = new List<(Rect Box, float Conf, int ClassId)>();

            while (sorted.Count > 0)
            {
                var best = sorted[0];
                kept.Add(best);
                sorted = sorted.Skip(1)
                    .Where(c => Iou(best.Box, c.Box) < NmsIouThreshold)
                    .ToList();
            }

            foreach (var d in kept)
            {
                string label = d.ClassId < _classNames.Length
                    ? _classNames[d.ClassId] : $"class{d.ClassId}";
                results.Add(new UiDetection(d.ClassId, label, d.Conf, d.Box));
            }
        }

        return results;
    }

    private static float Iou(Rect a, Rect b)
    {
        int ix1 = Math.Max(a.X, b.X);
        int iy1 = Math.Max(a.Y, b.Y);
        int ix2 = Math.Min(a.X + a.Width,  b.X + b.Width);
        int iy2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        if (ix2 <= ix1 || iy2 <= iy1) return 0f;
        float inter = (ix2 - ix1) * (iy2 - iy1);
        float union = a.Width * a.Height + b.Width * b.Height - inter;
        return union <= 0 ? 0f : inter / union;
    }

    private static string[] DefaultClassNames() =>
    [
        "button", "text_field", "image", "icon", "checkbox",
        "toggle", "tab", "product_card", "price_tag", "rating",
        "captcha_slider", "captcha_puzzle", "captcha_rotate",
        "shopee_error_f01", "shopee_error_d01",
        "shopee_error_m01", "shopee_error_m02",
        "account_restricted", "login_blocked",
        "add_to_cart_btn", "buy_now_btn", "quantity_plus", "quantity_minus",
        "search_bar", "back_arrow", "menu_icon",
        "shopee_error_f00"
    ];

    // -------------------------------------------------------------------------
    // IAsyncDisposable
    // -------------------------------------------------------------------------

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return ValueTask.CompletedTask;
        _sessionLock.EnterWriteLock();
        try
        {
            _session?.Dispose();
            _session = null;
        }
        finally
        {
            _sessionLock.ExitWriteLock();
        }
        _sessionLock.Dispose();
        _log.LogInformation("YoloOnnxVisionEngine disposed.");
        return ValueTask.CompletedTask;
    }
}

// =============================================================================
// CaptchaCircuitBreaker — confidence-based consecutive-frame detection
// =============================================================================

/// <summary>
/// Phát hiện captcha / lỗi từ danh sách detection và kích hoạt trip.
/// Ngưỡng: confidence ≥ 0.55 HOẶC 2 frame liên tiếp bất kể confidence.
/// </summary>
public sealed class CaptchaCircuitBreaker
{
    private static readonly HashSet<string> TriggerLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "captcha_slider", "captcha_puzzle", "captcha_rotate",
        "shopee_error_f00", "shopee_error_f01", "shopee_error_d01",
        "shopee_error_m01", "shopee_error_m02",
        "account_restricted", "login_blocked"
    };

    private const float HighConfidenceThreshold    = 0.55f;
    private const int   ConsecutiveFramesThreshold = 2;

    private readonly Lock _lock = new();
    private int _consecutiveTriggerCount;

    // ---- Event ----------------------------------------------------------------
    public event Action<string, float>? OnTriggered; // (label, confidence)

    /// <summary>
    /// Kiểm tra danh sách detection từ 1 frame.
    /// Trả về (triggered=true, label, confidence) nếu cần dừng automation.
    /// </summary>
    public (bool Triggered, string Label, float Confidence) Check(
        IReadOnlyList<UiDetection> detections)
    {
        UiDetection? bestTrigger = null;
        foreach (var d in detections)
        {
            if (!TriggerLabels.Contains(d.Label)) continue;
            if (bestTrigger is null || d.Confidence > bestTrigger.Confidence)
                bestTrigger = d;
        }

        if (bestTrigger is null)
        {
            lock (_lock) _consecutiveTriggerCount = 0;
            return (false, string.Empty, 0f);
        }

        bool shouldTrigger = false;
        lock (_lock)
        {
            if (bestTrigger.Confidence >= HighConfidenceThreshold)
            {
                _consecutiveTriggerCount = 0;
                shouldTrigger = true;
            }
            else if (++_consecutiveTriggerCount >= ConsecutiveFramesThreshold)
            {
                _consecutiveTriggerCount = 0;
                shouldTrigger = true;
            }
        }

        if (shouldTrigger)
        {
            OnTriggered?.Invoke(bestTrigger.Label, bestTrigger.Confidence);
            return (true, bestTrigger.Label, bestTrigger.Confidence);
        }

        return (false, bestTrigger.Label, bestTrigger.Confidence);
    }

    /// <summary>Kiểm tra từ IVisionEngine interface (IsCaptchaFrame trả về bool).</summary>
    public bool CheckFromVisionEngine(bool isCaptchaFrame)
    {
        bool shouldTrigger = false;
        lock (_lock)
        {
            if (!isCaptchaFrame)
            {
                _consecutiveTriggerCount = 0;
                return false;
            }

            if (++_consecutiveTriggerCount >= ConsecutiveFramesThreshold)
            {
                _consecutiveTriggerCount = 0;
                shouldTrigger = true;
            }
        }

        if (shouldTrigger)
        {
            OnTriggered?.Invoke("captcha_detected", 1.0f);
            return true;
        }

        return false;
    }
}
