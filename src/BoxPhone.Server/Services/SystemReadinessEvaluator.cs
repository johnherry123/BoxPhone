// ===========================================================================
// BoxPhone.Server.Services — SystemReadinessEvaluator
//
// Computes explicit 3-state system readiness (READY, DEGRADED, NOT_READY)
// from live database integrity, verified native dependencies, hardware tool
// availability, connected devices, and background service registration state.
// Never reports READY while optional/vision models or hardware dependencies
// are missing or running in stub mode.
// ===========================================================================
using BoxPhone.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;

namespace BoxPhone.Server.Services;

public static class SystemReadinessStates
{
    public const string Ready    = "READY";
    public const string Degraded = "DEGRADED";
    public const string NotReady = "NOT_READY";
}

public sealed record ReadinessProbeInput(
    DatabaseIntegrityResult           Database,
    bool                              HardwareEnabled,
    IReadOnlyList<NativeDependencyCheck> Dependencies,
    int                               ConnectedDevices,
    IReadOnlyList<string>             BackgroundServices,
    bool                              FfmpegAvailable,
    bool                              YoloStubMode,
    bool                              PaddleOcrAvailable);

public sealed record SystemReadinessReport(
    string                            Status,
    int                               HttpStatusCode,
    DatabaseIntegrityResult           Database,
    bool                              HardwareEnabled,
    int                               ConnectedDevices,
    IReadOnlyList<string>             UnavailableFeatures,
    IReadOnlyList<NativeDependencyCheck> Dependencies,
    IReadOnlyList<string>             BackgroundServices,
    bool                              FfmpegAvailable,
    bool                              YoloStubMode,
    bool                              PaddleOcrAvailable);

public sealed class SystemReadinessEvaluator
{
    private readonly DatabaseMaintenanceService    _dbMaint;
    private readonly IVisionEngine                 _vision;
    private readonly DeviceActorSupervisor         _supervisor;
    private readonly IConfiguration                _config;
    private readonly IEnumerable<IHostedService>   _hostedServices;

    internal Func<CancellationToken, Task<ReadinessProbeInput>>? ProbeOverrideForTests { get; set; }

    public SystemReadinessEvaluator(
        DatabaseMaintenanceService  dbMaint,
        IVisionEngine               vision,
        DeviceActorSupervisor       supervisor,
        IConfiguration              config,
        IEnumerable<IHostedService> hostedServices)
    {
        _dbMaint        = dbMaint;
        _vision         = vision;
        _supervisor     = supervisor;
        _config         = config;
        _hostedServices = hostedServices;
    }

    public async Task<SystemReadinessReport> EvaluateAsync(CancellationToken ct = default)
    {
        ReadinessProbeInput input = ProbeOverrideForTests is not null
            ? await ProbeOverrideForTests(ct)
            : await CollectLiveProbeInputAsync(ct);

        return EvaluateFromInput(input);
    }

    public static SystemReadinessReport EvaluateFromInput(ReadinessProbeInput input)
    {
        var unavailable = new List<string>();
        bool coreFailed = !input.Database.Healthy;

        foreach (var dep in input.Dependencies)
        {
            if (dep.Available)
                continue;

            unavailable.Add($"{dep.Name}: {dep.Detail ?? dep.Status}");
            bool requiredHere = dep.RequiredForFullMode
                || (input.HardwareEnabled && (dep.Name.Equals("ADB", StringComparison.OrdinalIgnoreCase)
                                           || dep.Name.Equals("scrcpy-server", StringComparison.OrdinalIgnoreCase)));
            if (requiredHere)
                coreFailed = true;
        }

        if (input.YoloStubMode && !unavailable.Any(u => u.StartsWith("YOLO", StringComparison.OrdinalIgnoreCase)))
            unavailable.Add("YOLO UI Vision: Running in stub mode");
        if (!input.FfmpegAvailable && !unavailable.Any(u => u.StartsWith("FFmpeg", StringComparison.OrdinalIgnoreCase)))
            unavailable.Add("FFmpeg 7.1 ABI: Missing");
        if (!input.PaddleOcrAvailable && !unavailable.Any(u => u.StartsWith("PaddleOCR", StringComparison.OrdinalIgnoreCase)))
            unavailable.Add("PaddleOCR ONNX: Stub/Unavailable");

        if (input.BackgroundServices.Count == 0)
        {
            coreFailed = true;
            unavailable.Add("BackgroundServices: No active background services registered");
        }

        string status;
        int httpCode;
        if (coreFailed)
        {
            status   = SystemReadinessStates.NotReady;
            httpCode = StatusCodes.Status503ServiceUnavailable;
        }
        else if (unavailable.Count > 0)
        {
            status   = SystemReadinessStates.Degraded;
            httpCode = StatusCodes.Status200OK;
        }
        else
        {
            status   = SystemReadinessStates.Ready;
            httpCode = StatusCodes.Status200OK;
        }

        return new SystemReadinessReport(
            Status:              status,
            HttpStatusCode:      httpCode,
            Database:            input.Database,
            HardwareEnabled:     input.HardwareEnabled,
            ConnectedDevices:    input.ConnectedDevices,
            UnavailableFeatures: unavailable,
            Dependencies:        input.Dependencies,
            BackgroundServices:  input.BackgroundServices,
            FfmpegAvailable:     input.FfmpegAvailable,
            YoloStubMode:        input.YoloStubMode,
            PaddleOcrAvailable:  input.PaddleOcrAvailable);
    }

    private async Task<ReadinessProbeInput> CollectLiveProbeInputAsync(CancellationToken ct)
    {
        var dbHealth = await _dbMaint.CheckIntegrityAsync(ct);
        bool hardwareEnabled = _config.GetValue("BoxPhone:HardwareEnabled", true);

        bool? yoloStub = _vision is YoloOnnxVisionEngine y ? y.IsStubMode : null;
        string yoloModelPath = _config["BoxPhone:YoloModelPath"] ?? "models/yolov8n_ui.onnx";
        string ocrModelPath  = _config["BoxPhone:OcrModelPath"]  ?? "models/paddleocr_rec.onnx";

        var openCvCheck   = VisionDependencyProbe.ProbeOpenCvSharp();
        var onnxCheck     = VisionDependencyProbe.ProbeOnnxRuntime();
        var ffmpegCheck   = VisionDependencyProbe.ProbeFfmpeg7();
        var yoloCheck     = VisionDependencyProbe.ProbeOnnxModel("YOLO ONNX Model", yoloModelPath, yoloStub);
        var ocrCheck      = VisionDependencyProbe.ProbeOnnxModel("PaddleOCR ONNX Model", ocrModelPath);

        string? adbPath    = RealDeviceTransportFactory.FindAdbExecutable();
        string? scrcpyPath = RealDeviceTransportFactory.FindScrcpyServerPath(_config);
        var adbCheck = new NativeDependencyCheck(
            "ADB",
            adbPath is not null,
            RequiredForFullMode: hardwareEnabled,
            adbPath is not null ? "Available" : "Missing",
            adbPath is not null ? "Android Debug Bridge executable located." : "adb executable not found on PATH, WinGet, or tools/.",
            adbPath);
        var scrcpyCheck = new NativeDependencyCheck(
            "scrcpy-server",
            scrcpyPath is not null,
            RequiredForFullMode: hardwareEnabled,
            scrcpyPath is not null ? "Available" : "Missing",
            scrcpyPath is not null ? "scrcpy-server binary located." : "scrcpy-server binary missing; USB H.264 mirroring unavailable.",
            scrcpyPath);

        var bgNames = _hostedServices
            .Select(s => s.GetType().Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        return new ReadinessProbeInput(
            Database:           dbHealth,
            HardwareEnabled:    hardwareEnabled,
            Dependencies:       [openCvCheck, onnxCheck, ffmpegCheck, yoloCheck, ocrCheck, adbCheck, scrcpyCheck],
            ConnectedDevices:   _supervisor.GetAllSnapshots().Count,
            BackgroundServices: bgNames,
            FfmpegAvailable:    ffmpegCheck.Available,
            YoloStubMode:       (yoloStub == true) || !yoloCheck.Available,
            PaddleOcrAvailable: ocrCheck.Available);
    }
}
