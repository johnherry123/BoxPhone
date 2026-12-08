// ===========================================================================
// BoxPhone.Server.Services — TelemetryBroadcastService
//
// IHostedService chạy nền:
//   • Mỗi 1000ms: collect DeviceActorSupervisor.GetAllSnapshots() → push
//     "OnFleetStatus" tới tất cả TelemetryHub clients.
//   • Subscribe DeviceActor.OnAlert → phát "OnCaptchaDetected" tức thì
//     kèm FrameSnapshot base64 khi AlertType = CaptchaDetected.
//
// Thread-safety: timer callback chạy single-threaded qua PeriodicTimer.
// Alert subscription: thêm/xóa handler thread-safe qua Interlocked flag.
// ===========================================================================
using Microsoft.AspNetCore.SignalR;
using BoxPhone.Server.Hubs;

namespace BoxPhone.Server.Services;

public sealed class TelemetryBroadcastService : BackgroundService
{
    private readonly DeviceActorSupervisor            _supervisor;
    private readonly IHubContext<TelemetryHub>        _hub;
    private readonly ShopeeAuthSessionManager?        _authSessions;
    private readonly ILogger<TelemetryBroadcastService> _log;

    // Track which DeviceActor instance is currently subscribed per serial so USB replugs re-subscribe cleanly.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceActor> _subscribed
        = new(StringComparer.OrdinalIgnoreCase);
    private CancellationToken _stoppingToken;

    public TelemetryBroadcastService(
        DeviceActorSupervisor            supervisor,
        IHubContext<TelemetryHub>        hub,
        ILogger<TelemetryBroadcastService> log,
        ShopeeAuthSessionManager?        authSessions = null)
    {
        _supervisor   = supervisor;
        _hub          = hub;
        _log          = log;
        _authSessions = authSessions;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000));

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await timer.WaitForNextTickAsync(stoppingToken);

                    // 1. Subscribe to any newly registered actors' OnAlert events
                    EnsureAlertSubscriptions();

                    // 2. Collect fleet snapshots: full fleet to admins, per-device snapshots to scoped operator groups
                    var snapshots = _supervisor.GetAllSnapshots();
                    var sendTasks = new List<Task>(1 + snapshots.Count)
                    {
                        _hub.Clients.Group(TelemetryHub.FleetAllGroup).SendAsync(
                            TelemetryHub.ServerMethods.OnFleetStatus,
                            snapshots,
                            stoppingToken)
                    };

                    foreach (var snap in snapshots)
                    {
                        sendTasks.Add(_hub.Clients.Group(TelemetryHub.ScopeGroup(snap.Serial)).SendAsync(
                            TelemetryHub.ServerMethods.OnFleetStatus,
                            new[] { snap },
                            stoppingToken));
                    }

                    await Task.WhenAll(sendTasks);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _log.LogError(ex, "[Telemetry] Broadcast error.");
                }
            }
        }
        finally
        {
            foreach (var kv in _subscribed)
            {
                if (_subscribed.TryRemove(kv.Key, out var actor))
                    actor.OnAlert -= OnActorAlertAsync;
            }
        }
    }

    // -------------------------------------------------------------------------

    private void EnsureAlertSubscriptions()
    {
        var activeSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var actor in _supervisor.All)
        {
            activeSerials.Add(actor.Serial);
            if (!_subscribed.TryGetValue(actor.Serial, out var prev) || !ReferenceEquals(prev, actor))
            {
                if (prev is not null)
                    prev.OnAlert -= OnActorAlertAsync;

                _subscribed[actor.Serial] = actor;
                actor.OnAlert += OnActorAlertAsync;
                _log.LogDebug("[Telemetry] Subscribed to alerts for {S}.", actor.Serial);
            }
        }

        foreach (var kv in _subscribed)
        {
            if (!activeSerials.Contains(kv.Key) && _subscribed.TryRemove(kv.Key, out var stale))
            {
                stale.OnAlert -= OnActorAlertAsync;
            }
        }
    }

    private async ValueTask OnActorAlertAsync(DeviceAlert alert)
    {
        try
        {
            if (alert.Type is AlertType.CaptchaDetected
                or AlertType.ManualInterventionRequired
                or AlertType.ErrorCodeFound
                or AlertType.CircuitBreakerTripped)
            {
                string? snapshotBase64 = alert.FrameSnapshot is { Length: > 0 } snap
                    ? Convert.ToBase64String(snap)
                    : null;

                var payload = new
                {
                    serial         = alert.DeviceSerial,
                    label          = alert.Type.ToString(),
                    errorCode      = alert.Type == AlertType.ErrorCodeFound ? alert.Detail : null,
                    detail         = alert.Detail,
                    snapshotBase64 = snapshotBase64,
                    timestampUtc   = alert.TimestampUtc
                };

                await _hub.Clients.Groups([TelemetryHub.FleetAllGroup, TelemetryHub.ScopeGroup(alert.DeviceSerial)]).SendAsync(
                    TelemetryHub.ServerMethods.OnCaptchaDetected,
                    payload,
                    _stoppingToken);

                if (_authSessions is not null && alert.Type is AlertType.ErrorCodeFound or AlertType.CaptchaDetected)
                {
                    string code = alert.Type == AlertType.ErrorCodeFound ? alert.Detail : "CAPTCHA_REQUIRED";
                    await _authSessions.TryRecordVisionDetectionAsync(alert.DeviceSerial, code, alert.Detail, _stoppingToken);
                }

                _log.LogWarning("[Telemetry] Security/CaptchaAlert ({Type}) broadcasted for {S}: {D}",
                    alert.Type, alert.DeviceSerial, alert.Detail);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[Telemetry] OnActorAlertAsync error for {S}.", alert.DeviceSerial);
        }
    }
}

