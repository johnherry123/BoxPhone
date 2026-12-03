// ===========================================================================
// BoxPhone.Vision — PaddleOcrOnnxEngine
// Lightweight ONNX OCR recognizer (PaddleOCR SVTR/CRNN recognition model)
// complementary to YoloOnnxVisionEngine for reading dynamic Shopee text:
//   • Product variant labels (color/size)
//   • Total checkout price after voucher discount
//   • Voucher exhaustion / error codes (F00/F01/D01/M01/M02)
// Falls back cleanly to stub mode if models/paddleocr_rec.onnx is not present.
// ===========================================================================
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BoxPhone.Vision;

public sealed record OcrRegionResult(Rect Region, string Text, float MeanConfidence);

public sealed class PaddleOcrOnnxEngine : IAsyncDisposable
{
    private readonly ILogger<PaddleOcrOnnxEngine> _log;
    private readonly string                       _modelPath;
    private readonly string[]                     _charset;
    private readonly ReaderWriterLockSlim         _sessionLock = new();
    private InferenceSession?                     _session;
    private bool                                  _stubMode;
    private int                                   _disposed;

    private const int RecInputHeight = 48;
    private const int RecMaxWidth    = 320;

    public bool IsStubMode => _stubMode || _session is null || !File.Exists(_modelPath);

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
            using var dmlOpts = new SessionOptions();
            try
            {
                dmlOpts.AppendExecutionProvider_DML(0);
                dmlOpts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                dmlOpts.EnableMemoryPattern    = false;
                _session  = new InferenceSession(_modelPath, dmlOpts);
                _stubMode = false;
                _log.LogInformation("PaddleOCR ONNX loaded with DirectML GPU from {Path} (charset={Len}).", _modelPath, _charset.Length);
                return Task.CompletedTask;
            }
            catch (Exception dmlEx)
            {
                _log.LogWarning(dmlEx, "PaddleOCR DirectML unavailable/failed — falling back to CPU.");
            }

            using var cpuOpts = new SessionOptions();
            cpuOpts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            cpuOpts.EnableMemoryPattern    = true;
            _session  = new InferenceSession(_modelPath, cpuOpts);
            _stubMode = false;
            _log.LogInformation("PaddleOCR ONNX loaded with CPU EP from {Path} (charset={Len}).", _modelPath, _charset.Length);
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
        if (frameBgr.Empty() || target.Width <= 0 || target.Height <= 0 || _stubMode || Volatile.Read(ref _disposed) != 0)
            return new OcrRegionResult(target, string.Empty, 0f);

        Rect clamped = target & new Rect(0, 0, frameBgr.Cols, frameBgr.Rows);
        if (clamped.Width <= 0 || clamped.Height <= 0)
            return new OcrRegionResult(target, string.Empty, 0f);

        using var crop = new Mat(frameBgr, clamped);
        using var bgrCrop = EnsureThreeChannelBgr(crop);
        int targetW = Math.Clamp((int)MathF.Ceiling(bgrCrop.Cols * (RecInputHeight / (float)Math.Max(1, bgrCrop.Rows))), 16, RecMaxWidth);
        using var resized = new Mat();
        Cv2.Resize(bgrCrop, resized, new OpenCvSharp.Size(targetW, RecInputHeight), 0, 0, InterpolationFlags.Linear);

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

        _sessionLock.EnterReadLock();
        try
        {
            var session = _session;
            if (session is null || Volatile.Read(ref _disposed) != 0)
                return new OcrRegionResult(target, string.Empty, 0f);

            string inputName = session.InputMetadata.Keys.First();
            using var results = session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
            var output = results[0].AsTensor<float>();

            return DecodeCtcGreedy(output, clamped);
        }
        finally
        {
            _sessionLock.ExitReadLock();
        }
    }

    internal static Mat EnsureThreeChannelBgr(Mat src)
    {
        if (src.Type() == MatType.CV_8UC3)
            return src.Clone();

        var dst = new Mat();
        if (src.Channels() == 1)
            Cv2.CvtColor(src, dst, ColorConversionCodes.GRAY2BGR);
        else if (src.Channels() == 4)
            Cv2.CvtColor(src, dst, ColorConversionCodes.BGRA2BGR);
        else
            src.ConvertTo(dst, MatType.CV_8UC3);
        return dst;
    }

    public IReadOnlyList<OcrRegionResult> RecognizeAll(Mat frameBgr, IEnumerable<Rect> regions)
        => regions.Select(r => RecognizeText(frameBgr, r)).ToList();

    private const float MinTokenConfidence = 0.35f;

    internal OcrRegionResult DecodeCtcGreedy(Tensor<float> logits, Rect region)
    {
        if (logits.Dimensions.Length < 3)
            return new OcrRegionResult(region, string.Empty, 0f);

        int steps      = logits.Dimensions[1];
        int numClasses = logits.Dimensions[2];
        if (steps <= 0 || numClasses <= 0)
            return new OcrRegionResult(region, string.Empty, 0f);

        var sb         = new System.Text.StringBuilder(steps);
        int prevIdx    = 0;
        float confSum  = 0f;
        int confCount  = 0;

        for (int t = 0; t < steps; t++)
        {
            int bestIdx  = 0;
            float maxLogit = float.MinValue;
            for (int c = 0; c < numClasses; c++)
            {
                float v = logits[0, t, c];
                if (v > maxLogit) { maxLogit = v; bestIdx = c; }
            }

            // Compute calibrated softmax probability of the argmax class at timestep t
            double sumExp = 0.0;
            for (int c = 0; c < numClasses; c++)
                sumExp += Math.Exp(Math.Clamp(logits[0, t, c] - maxLogit, -40f, 0f));

            float bestProb = sumExp > 0.0 ? (float)(1.0 / sumExp) : 0f;

            if (bestIdx > 0 && bestIdx != prevIdx && bestIdx - 1 < _charset.Length && bestProb >= MinTokenConfidence)
            {
                sb.Append(_charset[bestIdx - 1]);
                confSum += bestProb;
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
        return ValueTask.CompletedTask;
    }
}
