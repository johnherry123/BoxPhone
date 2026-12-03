// ===========================================================================
// BoxPhone.Server.Services — ProxyAutoRotationService
// ===========================================================================
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Application.Auth;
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
    private readonly ShopeeAuthSessionManager?         _authSessions;
    private readonly PublicShareTunnelService?         _shareTunnel;
    private readonly ILogger<ProxyAutoRotationService> _log;
    private readonly ConcurrentDictionary<string, (int FailCount, DateTimeOffset NextRetryUtc)> _healBackoff
        = new(StringComparer.OrdinalIgnoreCase);

    public ProxyAutoRotationService(
        IServiceScopeFactory              scopeFactory,
        PcUsbNetworkCoordinator           netCoordinator,
        DeviceActorSupervisor             supervisor,
        ILogger<ProxyAutoRotationService> log,
        HardKillSwitch?                   killSwitch   = null,
        ShopeeAuthSessionManager?         authSessions = null,
        PublicShareTunnelService?         shareTunnel  = null)
    {
        _scopeFactory   = scopeFactory;
        _netCoordinator = netCoordinator;
        _supervisor     = supervisor;
        _log            = log;
        _killSwitch     = killSwitch;
        _authSessions   = authSessions;
        _shareTunnel    = shareTunnel;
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

    internal async Task TickRotationCronAsync(CancellationToken ct)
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

            // Never interrupt an active Shopee login / OTP / manual captcha verification session
            if (_authSessions?.IsAuthSessionActive(dev.Serial) == true)
            {
                _log.LogInformation("[ProxyCron] Deferring rotation/probe for {Serial} — Shopee auth/OTP session is active.",
                    dev.Serial);
                continue;
            }

            if (profile.AutoRotateMinutes > 0 && _shareTunnel?.IsDeviceInActiveCustomerControl(dev.Serial) == true)
            {
                _log.LogInformation("[ProxyCron] Deferring auto-rotation for {Serial} — live Customer Share interactive control session is active.",
                    dev.Serial);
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
            // with exponential backoff (20s -> 40s -> 80s -> 160s -> max 300s) to avoid 429 storms.
            if (_killSwitch is not null && _killSwitch.GetState(dev.Serial) == KillSwitchState.Active)
            {
                var now = DateTimeOffset.UtcNow;
                if (_healBackoff.TryGetValue(dev.Serial, out var bo) && now < bo.NextRetryUtc)
                    continue;

                _log.LogInformation("[ProxyCron] Healing locked USB tunnel/proxy for {Serial}...", dev.Serial);
                var healRes = await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                    dev.Serial, requestedMode: null, forceRotate: false, ct, isBackgroundPoll: false);
                if (healRes.Success && _killSwitch.GetState(dev.Serial) != KillSwitchState.Active)
                {
                    _healBackoff.TryRemove(dev.Serial, out _);
                }
                else
                {
                    int nextCount = Math.Min(5, (_healBackoff.TryGetValue(dev.Serial, out var prev) ? prev.FailCount : 0) + 1);
                    int waitSec = Math.Min(300, 20 * (1 << (nextCount - 1)));
                    _healBackoff[dev.Serial] = (nextCount, now.AddSeconds(waitSec));
                }
                continue;
            }

            _healBackoff.TryRemove(dev.Serial, out _);

            // Refresh live outbound IP telemetry silently every ~120s (zero ADB shell calls, resilient to transient timeouts)
            if (DateTimeOffset.UtcNow - dev.LastSeenUtc >= TimeSpan.FromSeconds(120))
            {
                await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                    dev.Serial, requestedMode: null, forceRotate: false, ct, isBackgroundPoll: true);
            }
        }
    }
}
