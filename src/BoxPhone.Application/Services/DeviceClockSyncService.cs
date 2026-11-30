// ===========================================================================
// BoxPhone.Server.Services — DeviceClockSyncService
// NTP (UDP 123) cannot cross the tunnel, so every phone gets the PC clock periodically.
// ===========================================================================
using BoxPhone.Android.Commands;

namespace BoxPhone.Application.Services;

public sealed class DeviceClockSyncService : BackgroundService
{
    private readonly DeviceActorSupervisor              _supervisor;
    private readonly ILogger<DeviceClockSyncService>    _log;
    private readonly TimeSpan                           _interval;
    private readonly Dictionary<string, DateTimeOffset> _lastSync = new(StringComparer.OrdinalIgnoreCase);

    public DeviceClockSyncService(
        DeviceActorSupervisor supervisor, IConfiguration config, ILogger<DeviceClockSyncService> log)
    {
        _supervisor = supervisor;
        _log        = log;
        _interval   = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("BoxPhone:ClockSyncMinutes", 15), 1, 240));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }

            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) continue;

            var snapshots = _supervisor.GetAllSnapshots();
            var activeSerials = snapshots.Select(s => s.Serial).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string staleKey in _lastSync.Keys.Where(k => !activeSerials.Contains(k)).ToList())
                _lastSync.Remove(staleKey);

            foreach (var snap in snapshots)
            {
                if (snap.State is DeviceLifecycleState.Offline or DeviceLifecycleState.Bootstrapping
                    or DeviceLifecycleState.ResettingSession or DeviceLifecycleState.ShuttingDown)
                    continue;

                if (_lastSync.TryGetValue(snap.Serial, out var last) && DateTimeOffset.UtcNow - last < _interval)
                    continue;

                try
                {
                    await adb.ShellCommandAsync(snap.Serial, ClockCommands.SetTime(DateTimeOffset.UtcNow), stoppingToken);
                    _lastSync[snap.Serial] = DateTimeOffset.UtcNow;
                    _log.LogDebug("[{S}] Phone clock synced from PC.", snap.Serial);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _log.LogDebug("[{S}] Clock sync skipped: {Msg}", snap.Serial, ex.Message);
                }
            }
        }
    }
}
