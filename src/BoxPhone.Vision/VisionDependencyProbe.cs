// ===========================================================================
// BoxPhone.Vision — VisionDependencyProbe
//
// Runtime verification for unmanaged vision/audio dependencies:
//   • OpenCvSharp native core (Mat allocation)
//   • Microsoft.ML.OnnxRuntime native engine (SessionOptions creation)
//   • FFmpeg 7.1 ABI libraries (avcodec-61, avutil-59, swscale-8)
//   • YOLO & PaddleOCR ONNX model files + stub mode state
// ===========================================================================
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace BoxPhone.Vision;

public sealed record NativeDependencyCheck(
    string  Name,
    bool    Available,
    bool    RequiredForFullMode,
    string  Status,
    string? Detail = null,
    string? ResolvedPath = null);

public static class VisionDependencyProbe
{
    public static NativeDependencyCheck ProbeOpenCvSharp()
    {
        try
        {
            using var mat = new Mat(2, 2, MatType.CV_8UC3);
            bool ok = !mat.Empty() && mat.Width == 2 && mat.Height == 2;
            return new NativeDependencyCheck(
                "OpenCvSharp",
                ok,
                RequiredForFullMode: true,
                ok ? "Available" : "Failed",
                ok ? "Native Mat allocation verified." : "Empty Mat returned.");
        }
        catch (Exception ex)
        {
            return new NativeDependencyCheck("OpenCvSharp", false, true, "MissingOrBroken", ex.Message);
        }
    }

    public static NativeDependencyCheck ProbeOnnxRuntime()
    {
        try
        {
            using var opts = new SessionOptions();
            return new NativeDependencyCheck(
                "OnnxRuntime",
                true,
                RequiredForFullMode: true,
                "Available",
                "Native SessionOptions creation verified.");
        }
        catch (Exception ex)
        {
            return new NativeDependencyCheck("OnnxRuntime", false, true, "MissingOrBroken", ex.Message);
        }
    }

    public static NativeDependencyCheck ProbeFfmpeg7()
    {
        try
        {
            string? dir = H264FrameDecoder.ResolveFfmpegDirectory();
            if (dir is null)
            {
                return new NativeDependencyCheck(
                    "FFmpeg 7.1 ABI",
                    false,
                    RequiredForFullMode: false,
                    "Missing",
                    "FFmpeg 7.1 shared libraries (avcodec-61 / swscale-8) not found; server H.264 decode runs in SPS/PPS keyframe passthrough stub mode.");
            }

            bool hasAvUtil = File.Exists(Path.Combine(dir, "avutil-59.dll"))
                          || Directory.GetFiles(dir, "libavutil*.so.59*").Length > 0
                          || Directory.GetFiles(dir, "libavutil.59*.dylib").Length > 0;
            bool hasSwScale = File.Exists(Path.Combine(dir, "swscale-8.dll"))
                           || Directory.GetFiles(dir, "libswscale*.so.8*").Length > 0
                           || Directory.GetFiles(dir, "libswscale.8*.dylib").Length > 0;

            bool complete = hasAvUtil && hasSwScale;
            return new NativeDependencyCheck(
                "FFmpeg 7.1 ABI",
                complete,
                RequiredForFullMode: false,
                complete ? "Available" : "Incomplete",
                complete
                    ? "FFmpeg 7.1 (avcodec-61 + avutil-59 + swscale-8) verified."
                    : "avcodec-61 present but avutil-59 and/or swscale-8 missing in directory.",
                dir);
        }
        catch (Exception ex)
        {
            return new NativeDependencyCheck("FFmpeg 7.1 ABI", false, false, "Error", ex.Message);
        }
    }

    public static NativeDependencyCheck ProbeOnnxModel(string componentName, string? modelPath, bool? isStubOverride = null)
    {
        string path = string.IsNullOrWhiteSpace(modelPath) ? string.Empty : Path.GetFullPath(modelPath);
        bool fileExists = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        bool available = fileExists && isStubOverride != true;
        return new NativeDependencyCheck(
            componentName,
            available,
            RequiredForFullMode: false,
            available ? "Loaded" : (fileExists ? "StubMode" : "ModelMissing"),
            available
                ? "ONNX model file verified."
                : "ONNX model weights missing or stub mode active; visual classification/OCR disabled.",
            fileExists ? path : null);
    }
}
