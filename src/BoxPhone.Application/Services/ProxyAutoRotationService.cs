// ===========================================================================
// BoxPhone.Server.Services — ProxyAutoRotationService
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Infrastructure.Persistence;

namespace BoxPhone.Application.Services;

/// <summary>
/// Background cron worker for active proxy auto-rotation (e.g. 1 / 2 / 5 / 10 min intervals)
/// and periodic proxy drop detection.
/// </summary>
public sealed class ProxyAutoRotationService : BackgroundService
{
    private readonly IServiceScopeFactory              _scopeFactory;
    private readonly PcUsbNetworkCoordinator           _netCoordinator;
    private readonly DeviceActorSupervisor             _supervisor;
    private readonly HardKillSwitch?                   _killSwitch;
    private readonly ILogger<ProxyAutoRotationService> _log;

    public ProxyAutoRotationService(
        IServiceScopeFactory              scopeFactory,
        PcUsbNetworkCoordinator           netCoordinator,
        DeviceActorSupervisor             supervisor,
        ILogger<ProxyAutoRotationService> log,
        HardKillSwitch?                   killSwitch = null)
    {
        _scopeFactory   = scopeFactory;
        _netCoordinator = netCoordinator;
        _supervisor     = supervisor;
        _log            = log;
        _killSwitch     = killSwitch;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
                await TickRotationCronAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[ProxyCron] Tick warning.");
            }
        }
    }

    private async Task TickRotationCronAsync(CancellationToken ct)
    {
        var snapshots = _supervisor.GetAllSnapshots();
        if (snapshots.Count == 0) return;

        var eligibleSerials = snapshots
            .Where(s => s.State is not (
                DeviceLifecycleState.Offline or
                DeviceLifecycleState.Bootstrapping or
                DeviceLifecycleState.CaptchaDetected or
                DeviceLifecycleState.Faulted or
                DeviceLifecycleState.ResettingSession or
                DeviceLifecycleState.WaitingForIpRotation or
                DeviceLifecycleState.ShuttingDown))
            .Select(s => s.Serial)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (eligibleSerials.Count == 0) return;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        var activeProxyDevices = await db.Devices
            .AsNoTracking()
            .Where(d => d.AssignedProxyId != null)
            .ToListAsync(ct);

        var profilesById = await db.ProxyProfiles
            .AsNoTracking()
            .ToDictionaryAsync(p => p.Id, StringComparer.Ordinal, ct);

        foreach (var dev in activeProxyDevices)
        {
            if (!eligibleSerials.Contains(dev.Serial)) continue;
            if (string.IsNullOrWhiteSpace(dev.AssignedProxyId) ||
                !profilesById.TryGetValue(dev.AssignedProxyId, out var profile))
            {
                continue;
            }

            string? rotUrl = profile.RotationUrl ?? profile.ResetLinkUrl;
            bool isDcomHiLink = string.Equals(profile.Type, "DcomHiLink", StringComparison.OrdinalIgnoreCase);
            if (profile.AutoRotateMinutes > 0 && (isDcomHiLink || !string.IsNullOrWhiteSpace(rotUrl)))
            {
                var upstream = _netCoordinator.ProxyFactory.Create(dev.Serial);
                if (upstream.IsPinned)
                {
                    _log.LogInformation("[ProxyCron] Deferring auto-rotation for {Serial} — proxy is pinned for critical workflow.",
                        dev.Serial);
                    continue;
                }

                var elapsed = DateTimeOffset.UtcNow - (profile.LastRotatedUtc ?? profile.CreatedUtc);
                if (elapsed >= TimeSpan.FromMinutes(profile.AutoRotateMinutes))
                {
                    _log.LogInformation("[ProxyCron] Auto-rotating IP for {Serial} (interval={Min}m)...",
                        dev.Serial, profile.AutoRotateMinutes);
                    await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                        dev.Serial, requestedMode: null, forceRotate: true, ct);
                    continue;
                }
            }

            // Self-heal if an online device with an assigned proxy is currently locked by HardKillSwitch
            if (_killSwitch is not null && _killSwitch.GetState(dev.Serial) == KillSwitchState.Active)
            {
                _log.LogInformation("[ProxyCron] Healing locked USB tunnel/proxy for {Serial}...", dev.Serial);
                await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                    dev.Serial, requestedMode: null, forceRotate: false, ct, isBackgroundPoll: false);
                continue;
            }

            // Refresh live outbound IP telemetry silently every ~120s (zero ADB shell calls, resilient to transient timeouts)
            if (DateTimeOffset.UtcNow - dev.LastSeenUtc >= TimeSpan.FromSeconds(120))
            {
                await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                    dev.Serial, requestedMode: null, forceRotate: false, ct, isBackgroundPoll: true);
            }
        }
    }
}
