// ===========================================================================
// BoxPhone.Application.Services — VisionMonitoringService
//
// Periodically evaluates live decoded device frames from DecoderRegistry via
// IVisionEngine (no-op in stub mode when ONNX model weights are absent) and
// feeds detected F00/F01/CAPTCHA signals into DeviceActor & ShopeeAuthSessionManager.
// ===========================================================================
using BoxPhone.Application.Auth;

namespace BoxPhone.Application.Services;

public sealed class VisionMonitoringService : BackgroundService
{
    private readonly DeviceActorSupervisor            _supervisor;
    private readonly IVisionEngine?                   _visionEngine;
    private readonly ShopeeAuthSessionManager         _authSessions;
    private readonly ILogger<VisionMonitoringService> _log;

    public VisionMonitoringService(
        DeviceActorSupervisor            supervisor,
        ShopeeAuthSessionManager         authSessions,
        ILogger<VisionMonitoringService> log,
        IVisionEngine?                   visionEngine = null)
    {
        _supervisor   = supervisor;
        _authSessions = authSessions;
        _log          = log;
        _visionEngine = visionEngine;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_visionEngine is null)
            return;

        if (_visionEngine is YoloOnnxVisionEngine yolo)
        {
            await yolo.InitializeAsync(stoppingToken);
            if (yolo.IsStubMode)
            {
                _log.LogInformation("[VisionMonitor] ONNX model not found — staying in stub standby.");
                return;
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500), stoppingToken);
                await ScanActiveDevicesAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "[VisionMonitor] Scan loop warning.");
            }
        }
    }

    internal async Task ScanActiveDevicesAsync(CancellationToken ct)
    {
        if (_visionEngine is null) return;
        if (_visionEngine is YoloOnnxVisionEngine yolo && yolo.IsStubMode) return;

        foreach (var snap in _supervisor.GetAllSnapshots())
        {
            if (snap.State is DeviceLifecycleState.Offline
                or DeviceLifecycleState.ShuttingDown
                or DeviceLifecycleState.ResettingSession)
                continue;

            if (!DecoderRegistry.TryGet(snap.Serial, out var decoder) || decoder is null)
                continue;

            byte[]? jpeg = decoder.TryEncodeLatestJpeg(quality: 72);
            if (jpeg is not { Length: > 0 })
                continue;

            if (_supervisor.TryGet(snap.Serial, out var actor) && actor is DeviceActor da)
            {
                var syntheticFrame = new H264NalUnit(jpeg, Environment.TickCount64, true, 0, 0);
                var code = await da.EvaluateFrameWithVisionAsync(syntheticFrame, ct);
                if (code != AppErrorCode.None)
                {
                    string rawCode = code == AppErrorCode.Unknown ? "CAPTCHA" : code.ToString();
                    await _authSessions.TryRecordVisionDetectionAsync(
                        snap.Serial, rawCode, $"Vision AI detected {rawCode} on screen.", ct);
                }
            }
        }
    }
}
