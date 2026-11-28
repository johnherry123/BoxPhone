// ===========================================================================
// BoxPhone.Runtime.Vision — PaddleOcrOnnxEngine
// Lightweight ONNX OCR recognizer (PaddleOCR SVTR/CRNN recognition model)
// complementary to YoloOnnxVisionEngine for reading dynamic Shopee text:
//   • Product variant labels (color/size)
//   • Total checkout price after voucher discount
//   • Voucher exhaustion / error codes (F01/D01/M01/M02)
// Falls back cleanly to stub mode if models/paddleocr_rec.onnx is not present.
// ===========================================================================
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BoxPhone.Runtime.Vision;

public sealed record OcrRegionResult(Rect Region, string Text, float MeanConfidence);

public sealed class PaddleOcrOnnxEngine : IAsyncDisposable
{
    private readonly ILogger<PaddleOcrOnnxEngine> _log;
    private readonly string                       _modelPath;
    private readonly string[]                     _charset;
    private InferenceSession?                     _session;
    private bool                                  _stubMode;
    private int                                   _disposed;

    private const int RecInputHeight = 48;
    private const int RecMaxWidth    = 320;

    public bool IsStubMode => _stubMode;

    public PaddleOcrOnnxEngine(
        ILogger<PaddleOcrOnnxEngine> log,
        string    modelPath = "models/paddleocr_rec.onnx",
        string[]? charset   = null)
    {
        _log       = log;
        _modelPath = modelPath;
        _charset   = charset ?? DefaultVietnameseAsciiCharset();
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_modelPath))
        {
            _log.LogWarning("PaddleOCR ONNX model not found at {Path}. Running OCR in stub mode.", _modelPath);
            _stubMode = true;
            return Task.CompletedTask;
        }

        try
        {
            var opts = new SessionOptions();
            try { opts.AppendExecutionProvider_DML(0); }
            catch { opts = new SessionOptions(); }

            opts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            _session  = new InferenceSession(_modelPath, opts);
            _stubMode = false;
            _log.LogInformation("PaddleOCR ONNX loaded from {Path} (charset={Len}).", _modelPath, _charset.Length);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "PaddleOCR ONNX initialization failed — stub mode active.");
            _stubMode = true;
        }

        return Task.CompletedTask;
    }

    public OcrRegionResult RecognizeText(Mat frameBgr, Rect? roi = null)
    {
        Rect target = roi ?? new Rect(0, 0, frameBgr.Cols, frameBgr.Rows);
        if (frameBgr.Empty() || target.Width <= 0 || target.Height <= 0 || _stubMode || _session is null)
            return new OcrRegionResult(target, string.Empty, 0f);

        Rect clamped = target & new Rect(0, 0, frameBgr.Cols, frameBgr.Rows);
        if (clamped.Width <= 0 || clamped.Height <= 0)
            return new OcrRegionResult(target, string.Empty, 0f);

        using var crop    = new Mat(frameBgr, clamped);
        int targetW       = Math.Clamp((int)MathF.Ceiling(crop.Cols * (RecInputHeight / (float)Math.Max(1, crop.Rows))), 16, RecMaxWidth);
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new OpenCvSharp.Size(targetW, RecInputHeight), 0, 0, InterpolationFlags.Linear);

        var tensor = new DenseTensor<float>([1, 3, RecInputHeight, targetW]);
        unsafe
        {
            byte* p = (byte*)resized.DataPointer;
            int stride = (int)resized.Step();
            for (int y = 0; y < RecInputHeight; y++)
            {
                byte* row = p + y * stride;
                for (int x = 0; x < targetW; x++)
                {
                    // BGR -> normalized [-1, 1] CHW
                    tensor[0, 0, y, x] = (row[x * 3 + 0] / 255f - 0.5f) / 0.5f;
                    tensor[0, 1, y, x] = (row[x * 3 + 1] / 255f - 0.5f) / 0.5f;
                    tensor[0, 2, y, x] = (row[x * 3 + 2] / 255f - 0.5f) / 0.5f;
                }
            }
        }

        string inputName = _session.InputMetadata.Keys.First();
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
        var output = results[0].AsTensor<float>();

        return DecodeCtcGreedy(output, clamped);
    }

    public IReadOnlyList<OcrRegionResult> RecognizeAll(Mat frameBgr, IEnumerable<Rect> regions)
        => regions.Select(r => RecognizeText(frameBgr, r)).ToList();

    private OcrRegionResult DecodeCtcGreedy(Tensor<float> logits, Rect region)
    {
        if (logits.Dimensions.Length < 3)
            return new OcrRegionResult(region, string.Empty, 0f);

        int steps      = logits.Dimensions[1];
        int numClasses = logits.Dimensions[2];
        var sb         = new System.Text.StringBuilder(steps);
        int prevIdx    = 0;
        float confSum  = 0f;
        int confCount  = 0;

        for (int t = 0; t < steps; t++)
        {
            int bestIdx  = 0;
            float bestP  = float.MinValue;
            for (int c = 0; c < numClasses; c++)
            {
                float v = logits[0, t, c];
                if (v > bestP) { bestP = v; bestIdx = c; }
            }

            if (bestIdx > 0 && bestIdx != prevIdx && bestIdx - 1 < _charset.Length)
            {
                sb.Append(_charset[bestIdx - 1]);
                confSum += bestP;
                confCount++;
            }
            prevIdx = bestIdx;
        }

        float meanConf = confCount > 0 ? Math.Clamp(confSum / confCount, 0f, 1f) : 0f;
        return new OcrRegionResult(region, sb.ToString().Trim(), meanConf);
    }

    private static string[] DefaultVietnameseAsciiCharset()
    {
        const string chars = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyzđĐ.,:-+/%()[]₫";
        return chars.Select(c => c.ToString()).ToArray();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return ValueTask.CompletedTask;
        _session?.Dispose();
        _session = null;
        return ValueTask.CompletedTask;
    }
}
