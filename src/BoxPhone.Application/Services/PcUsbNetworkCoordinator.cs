// ===========================================================================
// BoxPhone.Server.Services — PcUsbNetworkCoordinator
//
// Central coordinator for Zero-App, Zero-Leak BoxPhone Proxy Networking:
//   • NEVER allows phone traffic to exit via the PC's real WAN IP.
//   • Enforces WiFi=OFF, 4G=OFF, http_proxy=:0 and transparent Kernel Redirect (sing-box GID 23333).
//   • Rejects hosting=true and Datacenter/Cloud/VPN ASNs via AsnValidator before releasing HardKillSwitch.
//   • Enforces Impossible-Travel protection on IP rotation: Pause Actor -> Engage KillSwitch ->
//     am force-stop target apps + 800ms settle -> Rotate IP -> Verify ASN -> Release KillSwitch -> Restore Actor.
// ===========================================================================
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Android.Adb;
using BoxPhone.Android.Bootstrapping;
using BoxPhone.Android.Commands;

namespace BoxPhone.Application.Services;

public sealed class PcUsbNetworkCoordinator
{
    private static readonly SocketsHttpHandler DirectProbeHandler = new()
    {
        UseProxy                 = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 8
    };
    private static readonly HttpClient DirectProbeHttp = new(DirectProbeHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private const int ForceStopSettleDelayMs = 800;

    private readonly IServiceScopeFactory             _scopeFactory;
    private readonly ILoggerFactory                   _loggerFactory;
    private readonly HardKillSwitch                   _killSwitch;
    private readonly DeviceActorSupervisor            _supervisor;
    private readonly ILogger<PcUsbNetworkCoordinator> _log;
    private readonly bool                             _allowUnrootedVpnFallback;
    private readonly bool                             _requireZeroTunStealth;
    private readonly IUpstreamProxyFactory            _proxyFactory;

    public bool KeepUnderlyingNetwork { get; }

    private readonly Func<string, string, CancellationToken, ValueTask<string>>? _shellExecutorOverride;
    private readonly Func<string, CancellationToken, ValueTask<bool>>?           _tunnelBootstrapperOverride;
    private readonly Func<CancellationToken, Task<string>>?                      _pcWanIpOverride;
    private readonly Action<string, KillSwitchState>?                            _killSwitchObserver;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _deviceLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _bgFailCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CancellationTokenSource>> _activeNetOpCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _netOpCtsLock = new();
    private readonly ConcurrentDictionary<string, int> _activeSessionResets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string PreRotateIp, DateTimeOffset StartedUtc)> _recentManualRotations
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _pcWanLock           = new(1, 1);
    public static readonly SemaphoreSlim ProxyAssignmentLock = new(1, 1);

    public SemaphoreSlim GetDeviceLock(string serial)
        => _deviceLocks.GetOrAdd(serial, static _ => new SemaphoreSlim(1, 1));

    public bool IsSessionResetActive(string serial)
        => _activeSessionResets.TryGetValue(serial, out int v) && v > 0;

    public void SetSessionResetActive(string serial, bool active)
    {
        if (active)
        {
            _activeSessionResets.AddOrUpdate(serial, 1, (_, prev) => Math.Max(0, prev) + 1);
        }
        else
        {
            _activeSessionResets.AddOrUpdate(serial, 0, (_, prev) => Math.Max(0, prev - 1));
            if (_activeSessionResets.TryGetValue(serial, out int remaining) && remaining <= 0)
                _activeSessionResets.TryRemove(new KeyValuePair<string, int>(serial, 0));
        }
    }

    public bool CancelActiveNetworkOperation(string serial)
    {
        List<CancellationTokenSource>? snapshot = null;
        lock (_netOpCtsLock)
        {
            if (_activeNetOpCts.TryGetValue(serial, out var list) && list.Count > 0)
                snapshot = [.. list];
        }

        if (snapshot is null) return false;
        bool cancelled = false;
        foreach (var cts in snapshot)
        {
            try { cts.Cancel(); cancelled = true; }
            catch { }
        }
        return cancelled;
    }

    public bool TryGetRecentManualRotationBaselineIp(string serial, TimeSpan maxAge, out string preRotateIp)
    {
        if (_recentManualRotations.TryGetValue(serial, out var entry) &&
            !string.IsNullOrWhiteSpace(entry.PreRotateIp) &&
            DateTimeOffset.UtcNow - entry.StartedUtc <= maxAge)
        {
            preRotateIp = entry.PreRotateIp;
            return true;
        }
        preRotateIp = string.Empty;
        return false;
    }

    public void ClearRecentManualRotation(string serial)
        => _recentManualRotations.TryRemove(serial, out _);

    private string         _cachedPcWanIp   = string.Empty;
    private DateTimeOffset _cachedPcWanTime = DateTimeOffset.MinValue;

    public PcUsbNetworkCoordinator(
        IServiceScopeFactory             scopeFactory,
        ILoggerFactory                   loggerFactory,
        HardKillSwitch                   killSwitch,
        DeviceActorSupervisor            supervisor,
        ILogger<PcUsbNetworkCoordinator> log,
        IConfiguration?                  config       = null,
        IUpstreamProxyFactory?           proxyFactory = null)
    {
        _scopeFactory             = scopeFactory;
        _loggerFactory            = loggerFactory;
        _killSwitch               = killSwitch;
        _supervisor               = supervisor;
        _log                      = log;
        _allowUnrootedVpnFallback = config?.GetValue<bool>("BoxPhone:AllowUnrootedVpnFallback", false) ?? false;
        _requireZeroTunStealth    = config?.GetValue<bool>(NetworkLinkPolicy.RequireZeroTunConfigKey, NetworkLinkPolicy.RequireZeroTunStealth)
                                 ?? NetworkLinkPolicy.RequireZeroTunStealth;
        KeepUnderlyingNetwork     = config?.GetValue<bool>(NetworkLinkPolicy.ConfigKey, false) ?? false;
        _proxyFactory             = proxyFactory ?? new DatabaseUpstreamProxyFactory(scopeFactory, loggerFactory);
    }

    internal PcUsbNetworkCoordinator(
        IServiceScopeFactory                                        scopeFactory,
        ILoggerFactory                                              loggerFactory,
        HardKillSwitch                                              killSwitch,
        DeviceActorSupervisor                                       supervisor,
        ILogger<PcUsbNetworkCoordinator>                            log,
        bool                                                        allowUnrootedVpnFallback,
        Func<string, string, CancellationToken, ValueTask<string>>? shellExecutorOverride      = null,
        Func<string, CancellationToken, ValueTask<bool>>?           tunnelBootstrapperOverride = null,
        IUpstreamProxyFactory?                                      proxyFactoryOverride       = null,
        Func<CancellationToken, Task<string>>?                      pcWanIpOverride            = null,
        Action<string, KillSwitchState>?                            killSwitchObserver         = null,
        bool                                                        keepUnderlyingNetwork      = false)
    {
        _scopeFactory               = scopeFactory;
        _loggerFactory              = loggerFactory;
        _killSwitch                 = killSwitch;
        _supervisor                 = supervisor;
        _log                        = log;
        _allowUnrootedVpnFallback   = allowUnrootedVpnFallback;
        _requireZeroTunStealth      = !allowUnrootedVpnFallback;
        KeepUnderlyingNetwork       = keepUnderlyingNetwork;
        _shellExecutorOverride      = shellExecutorOverride;
        _tunnelBootstrapperOverride = tunnelBootstrapperOverride;
        _proxyFactory               = proxyFactoryOverride ?? new DatabaseUpstreamProxyFactory(scopeFactory, loggerFactory);
        _pcWanIpOverride            = pcWanIpOverride;
        _killSwitchObserver         = killSwitchObserver;
    }

    public sealed record NetworkApplyResult(
        bool    Success,
        string  Serial,
        string  Mode,
        string  PublicIp,
        string  Isp,
        string  Timezone,
        int     LatencyMs,
        string  Message);

    public IUpstreamProxyFactory ProxyFactory => _proxyFactory;

    public bool AllowUnrootedVpnFallback => _allowUnrootedVpnFallback;
    public bool RequireZeroTunStealth    => _requireZeroTunStealth;

    private void EngageKillSwitch(string serial, KillReason reason)
    {
        _killSwitch.Engage(serial, reason);
        _killSwitchObserver?.Invoke(serial, KillSwitchState.Active);
    }

    private void ReleaseKillSwitch(string serial)
    {
        if (IsSessionResetActive(serial))
            return;

        _killSwitch.Release(serial);
        _killSwitchObserver?.Invoke(serial, KillSwitchState.Released);
    }

    internal async Task RecoverAndroidDnsIfBrokenAsync(string serial, CancellationToken ct)
    {
        if (!KeepUnderlyingNetwork)
            return;

        if (_shellExecutorOverride is null && ScrcpyControlRegistry.SharedAdb is null)
            return;

        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(TimeSpan.FromSeconds(18));
            string output = await ExecuteShellIfAvailableAsync(serial, RadioCommands.RecoverDnsIfBroken, dnsCts.Token);
            if (output.Contains("BP_WIFI_DNS_RECOVERED", StringComparison.Ordinal))
            {
                _log.LogInformation(
                    "[{S}] Recovered Android netd BROKEN DNS state via fresh Wi-Fi NetId after Kill-Switch release.",
                    serial);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "[{S}] Non-fatal post-release DNS recovery warning.", serial);
        }
    }

    private ValueTask<string> ExecuteShellIfAvailableAsync(string serial, string command, CancellationToken ct)
    {
        if (_shellExecutorOverride is not null)
            return _shellExecutorOverride(serial, command, ct);

        if (ScrcpyControlRegistry.SharedAdb is { } adb)
            return adb.ShellCommandAsync(serial, command, ct);

        return ValueTask.FromResult(string.Empty);
    }

    internal async Task<string> GetPcRealWanIpAsync(CancellationToken ct)
    {
        if (_pcWanIpOverride is not null)
            return await _pcWanIpOverride(ct);

        await _pcWanLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(_cachedPcWanIp) &&
                DateTimeOffset.UtcNow - _cachedPcWanTime < TimeSpan.FromMinutes(5))
            {
                return _cachedPcWanIp;
            }

            string resolved = string.Empty;
            try
            {
                var meta = await IpMetadataProbe.QueryDirectAsync(DirectProbeHttp, ct);
                if (System.Net.IPAddress.TryParse(meta.Ip, out _))
                    resolved = meta.Ip;
            }
            catch when (!ct.IsCancellationRequested) { }

            if (string.IsNullOrEmpty(resolved))
            {
                try
                {
                    string txt = (await DirectProbeHttp.GetStringAsync("https://api.ipify.org/?format=text", ct)).Trim();
                    if (System.Net.IPAddress.TryParse(txt, out _))
                        resolved = txt;
                }
                catch when (!ct.IsCancellationRequested) { }
            }

            if (!string.IsNullOrEmpty(resolved))
            {
                _cachedPcWanIp   = resolved;
                _cachedPcWanTime = DateTimeOffset.UtcNow;
                return _cachedPcWanIp;
            }

            throw new InvalidOperationException("Không thể xác thực IP WAN thật của máy tính — giữ HardKillSwitch ở trạng thái khóa để chống trùng IP.");
        }
        finally
        {
            _pcWanLock.Release();
        }
    }

    public async Task<NetworkApplyResult> ApplyAndVerifyDeviceNetworkAsync(
        string serial,
        string? requestedMode    = null,
        bool    forceRotate      = false,
        CancellationToken ct     = default,
        bool    isBackgroundPoll = false)
    {
        if (IsSessionResetActive(serial))
        {
            return new NetworkApplyResult(
                false, serial, "pc-proxy", string.Empty, string.Empty, string.Empty, 0,
                "Thiết bị đang trong tiến trình Chuyển Phiên (Reset 6 Bước) — tạm hoãn thao tác mạng ngoài.");
        }

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_netOpCtsLock)
        {
            if (!_activeNetOpCts.TryGetValue(serial, out var list))
            {
                list = [];
                _activeNetOpCts[serial] = list;
            }
            list.Add(opCts);
        }

        var gate = GetDeviceLock(serial);
        try
        {
            await gate.WaitAsync(opCts.Token);
            try
            {
                if (IsSessionResetActive(serial))
                {
                    return new NetworkApplyResult(
                        false, serial, "pc-proxy", string.Empty, string.Empty, string.Empty, 0,
                        "Thiết bị đang trong tiến trình Chuyển Phiên (Reset 6 Bước).");
                }
                return await ApplyAndVerifyCoreAsync(serial, requestedMode, forceRotate, isBackgroundPoll, opCts.Token);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsSessionResetActive(serial))
        {
            return new NetworkApplyResult(
                false, serial, "pc-proxy", string.Empty, string.Empty, string.Empty, 0,
                "Đã nhường quyền xoay IP cho tiến trình Chuyển Phiên (Reset 6 Bước).");
        }
        finally
        {
            lock (_netOpCtsLock)
            {
                if (_activeNetOpCts.TryGetValue(serial, out var list))
                {
                    list.Remove(opCts);
                    if (list.Count == 0)
                        _activeNetOpCts.Remove(serial);
                }
            }
        }
    }

    private async Task<NetworkApplyResult> ApplyAndVerifyCoreAsync(
        string serial,
        string? requestedMode,
        bool    forceRotate,
        bool    isBackgroundPoll,
        CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb;

        using var scope = _scopeFactory.CreateScope();
        var db  = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        var dev = await db.Devices.FindAsync([serial], ct);
        if (dev is null)
        {
            dev = new DeviceEntity { Serial = serial, NetworkMode = "pc-proxy", LastSeenUtc = DateTimeOffset.UtcNow };
            db.Devices.Add(dev);
        }

        // Enforce strict kernel-redirect proxy mode — NEVER enable WiFi or set global http_proxy!
        dev.NetworkMode = "pc-proxy";

        // 1. Apply physical Zero-Leak link on phone (WiFi=OFF, 4G=OFF, http_proxy=:0 + Root sing-box Redirect)
        if (!isBackgroundPoll && (_tunnelBootstrapperOverride is not null || adb is not null))
        {
            bool tunnelOk;
            try
            {
                await ExecuteShellIfAvailableAsync(
                    serial,
                    RadioCommands.Apply(KeepUnderlyingNetwork) + "; " +
                    ProxyCommands.ClearSystemHttpProxy + "; " +
                    $"settings put global captive_portal_mode {(KeepUnderlyingNetwork ? 1 : 0)}; " +
                    "settings put global download_manager_max_bytes_over_mobile 5368709120; " +
                    "settings put global download_manager_recommended_max_bytes_over_mobile 5368709120",
                    ct);

                bool requireZeroTun = _requireZeroTunStealth || (NetworkLinkPolicy.RequireZeroTunStealth && !_allowUnrootedVpnFallback);
                bool allowVpnFallback = NetworkLinkPolicy.AllowVpnFallbackForDevice(
                    _allowUnrootedVpnFallback, dev.TargetPackage, requireZeroTun);

                tunnelOk = _tunnelBootstrapperOverride is not null
                    ? await _tunnelBootstrapperOverride(serial, ct)
                    : await EnsureUsbCableTunnelAsync(adb!, serial, ct, allowVpnFallback);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "[{S}] Kernel tunnel bootstrap failed.", serial);
                tunnelOk = false;
            }

            if (!tunnelOk)
            {
                EngageKillSwitch(serial, KillReason.ProxyDisconnected);
                dev.LastKnownIp  = null;
                dev.LastKnownIsp = null;
                await db.SaveChangesAsync(ct);

                if (_supervisor.TryGet(serial, out var tAct) && tAct is DeviceActor ctAct)
                {
                    ctAct.UpdateNetworkTelemetry(string.Empty, 0);
                    if (NetworkLinkPolicy.RequireZeroTunStealth || NetworkLinkPolicy.IsProtectedTargetApp(dev.TargetPackage))
                        ctAct.TripCircuitBreaker("RequireZeroTunStealth: Lost Root on protected device — VpnApkBootstrapper fallback strictly blocked");
                }

                return new NetworkApplyResult(
                    false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                    "Lỗi đường hầm Kernel Root Redirect/TProxy (máy mất quyền Root hoặc thiếu sing-box) — Đã KHÓA CỨNG HardKillSwitch, chặn tụt ngầm về VPN APK!");
            }
        }

        // 2. STRICT 1-DEVICE = 1-UNIQUE-PROXY (serialized across concurrent onboarding threads):
        ProxyProfileEntity? assignedProfile = null;
        await ProxyAssignmentLock.WaitAsync(ct);
        try
        {
            var usedByOthers = (await db.Devices
                .Where(d => d.AssignedProxyId != null && d.Serial != serial)
                .Select(d => d.AssignedProxyId!)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(dev.AssignedProxyId) && usedByOthers.Contains(dev.AssignedProxyId))
            {
                dev.AssignedProxyId = null;
                dev.ProxyProfileId  = null;
            }

            if (string.IsNullOrWhiteSpace(dev.AssignedProxyId))
            {
                var free = await db.ProxyProfiles.FirstOrDefaultAsync(p => !usedByOthers.Contains(p.Id), ct);
                if (free is not null)
                {
                    dev.AssignedProxyId = free.Id;
                    dev.ProxyProfileId  = free.Id;
                }
            }

            if (!string.IsNullOrWhiteSpace(dev.AssignedProxyId))
                assignedProfile = await db.ProxyProfiles.FindAsync([dev.AssignedProxyId], ct);

            // 3. STRICT ZERO-LEAK & ZERO-SHARED-IP INVARIANT:
            if (assignedProfile is null)
            {
                EngageKillSwitch(serial, KillReason.ProxyDisconnected);
                dev.AssignedProxyId   = null;
                dev.ProxyProfileId    = null;
                dev.LastKnownIp       = null;
                dev.LastKnownIsp      = null;
                dev.LastKnownTimezone = null;
                await db.SaveChangesAsync(ct);

                if (_supervisor.TryGet(serial, out var a0) && a0 is DeviceActor ca0)
                    ca0.UpdateNetworkTelemetry(string.Empty, 0);

                return new NetworkApplyResult(
                    false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                    "Đã khóa mạng! Mỗi điện thoại bắt buộc phải có 1 Proxy riêng biệt (không dùng chung IP) — hãy nạp thêm Proxy cho máy này.");
            }

            await db.SaveChangesAsync(ct);
        }
        finally
        {
            ProxyAssignmentLock.Release();
        }
        var dynProxy = _proxyFactory.Create(serial);
        DeviceActor? targetActor = _supervisor.TryGet(serial, out var foundActor) ? foundActor as DeviceActor : null;

        // 4. IMPOSSIBLE-TRAVEL PROTECTION ON IP ROTATION (Cron AutoRotate & Manual Rotate):
        //    1) Pause DeviceActor workflow -> 2) Engage HardKillSwitch ->
        //    3) am force-stop Shopee/TikTok/TargetPackage + wait 800ms -> 4) Rotate Proxy IP
        if (forceRotate)
        {
            try
            {
                string? baselineIp = !string.IsNullOrWhiteSpace(dev.LastKnownIp)
                    ? dev.LastKnownIp
                    : assignedProfile.LastPublicIp;
                if (!string.IsNullOrWhiteSpace(baselineIp))
                    _recentManualRotations[serial] = (baselineIp!, DateTimeOffset.UtcNow);

                if (targetActor is not null)
                    await targetActor.PauseWorkflowAsync(ct);

                EngageKillSwitch(serial, KillReason.IpRotationInProgress);

                string forceStopCmd = AppCommands.BuildForceStop(dev.TargetPackage);
                try
                {
                    await ExecuteShellIfAvailableAsync(serial, forceStopCmd, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "[{S}] Force-stop warning before IP rotation.", serial);
                }

                await Task.Delay(ForceStopSettleDelayMs, ct);

                var rot = await dynProxy.RotateIpAsync(ct);
                if (!rot.Success)
                {
                    await SaveFailureStateAsync(db, dev, assignedProfile, clearIp: false);
                    targetActor?.CompleteExternalIpRotation(false, string.Empty, 0);
                    return new NetworkApplyResult(
                        false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                        rot.FailureReason ?? "Không thể xoay IP — Kill-Switch đang khóa cứng để chống lộ IP thật!");
                }
            }
            catch (Exception ex)
            {
                EngageKillSwitch(serial, KillReason.IpRotationInProgress);
                await SaveFailureStateAsync(db, dev, assignedProfile, clearIp: ex is not OperationCanceledException);
                targetActor?.CompleteExternalIpRotation(false, string.Empty, 0);
                if (ex is OperationCanceledException) throw;
                return new NetworkApplyResult(
                    false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                    $"Lỗi xoay IP ({ex.Message}) — HardKillSwitch đang khóa cứng!");
            }
        }

        // 5. Verify Proxy outbound IP via AsnValidator (hosting==false, non-Datacenter ASN) AND Proxy IP != PC Real WAN IP!
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(12_000);

            var pcWanTask = GetPcRealWanIpAsync(probeCts.Token);
            var metaTask  = IpMetadataProbe.QueryViaProxyAsync(dynProxy, probeCts.Token).AsTask();
            await Task.WhenAll(pcWanTask, metaTask);

            string pcRealWanIp = await pcWanTask;
            var    meta        = await metaTask;

            if (string.IsNullOrEmpty(meta.Ip))
                throw new IOException("Không nhận được địa chỉ IP từ Proxy.");

            if (string.IsNullOrWhiteSpace(pcRealWanIp))
                throw new InvalidOperationException("Không xác thực được IP WAN thật của máy tính — từ chối mở khóa HardKillSwitch.");

            if (string.Equals(meta.Ip, pcRealWanIp, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"IP của Proxy ({meta.Ip}) trùng với IP thật của máy tính — Đã chặn ngay để chống lộ IP!");
            }

            // 5b. DUPLICATE PUBLIC IP COLLISION GUARD ACROSS MULTIPLE PHONES:
            var onlineSet = _supervisor.GetAllSnapshots().Select(s => s.Serial).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ipCandidates = await db.Devices
                .AsNoTracking()
                .Where(d => d.Serial != serial && d.LastKnownIp == meta.Ip)
                .Select(d => new { d.Serial, d.DisplayName })
                .ToListAsync(ct);
            var collidingDevice = ipCandidates.FirstOrDefault(d => onlineSet.Contains(d.Serial));

            if (collidingDevice is not null)
            {
                string? rotUrl = assignedProfile.RotationUrl ?? assignedProfile.ResetLinkUrl;
                if (!forceRotate && !string.IsNullOrWhiteSpace(rotUrl))
                {
                    var autoRot = await dynProxy.RotateIpAsync(ct);
                    if (autoRot.Success && !string.Equals(autoRot.NewIp, meta.Ip, StringComparison.Ordinal))
                    {
                        meta = await IpMetadataProbe.QueryViaProxyAsync(dynProxy, probeCts.Token);
                        if (string.Equals(meta.Ip, pcRealWanIp, StringComparison.Ordinal))
                            throw new InvalidOperationException($"IP của Proxy ({meta.Ip}) trùng với IP thật của máy tính — Đã chặn ngay để chống lộ IP!");

                        ipCandidates = await db.Devices
                            .AsNoTracking()
                            .Where(d => d.Serial != serial && d.LastKnownIp == meta.Ip)
                            .Select(d => new { d.Serial, d.DisplayName })
                            .ToListAsync(ct);
                        collidingDevice = ipCandidates.FirstOrDefault(d => onlineSet.Contains(d.Serial));
                    }
                }

                if (collidingDevice is not null)
                {
                    EngageKillSwitch(serial, KillReason.ProxyDisconnected);
                    dev.LastKnownIp = null;
                    await db.SaveChangesAsync(ct);
                    if (forceRotate)
                        targetActor?.CompleteExternalIpRotation(false, string.Empty, 0);
                    else
                        targetActor?.UpdateNetworkTelemetry(string.Empty, 0);

                    string otherLabel = collidingDevice.DisplayName ?? collidingDevice.Serial;
                    return new NetworkApplyResult(
                        false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                        $"Chặn trùng IP ({meta.Ip})! Địa chỉ này đang dùng trên máy '{otherLabel}' — Mỗi máy bắt buộc dùng 1 Proxy có IP riêng biệt!");
                }
            }

            _bgFailCounts[serial] = 0;

            // Proxy is verified 100% clean (hosting=false, clean ASN), distinct from PC IP, and unique across fleet → Release Kill-Switch!
            bool killSwitchWasActive = _killSwitch.GetState(serial) == KillSwitchState.Active;
            ReleaseKillSwitch(serial);
            if (killSwitchWasActive || !isBackgroundPoll)
                await RecoverAndroidDnsIfBrokenAsync(serial, ct);

            dev.LastKnownIp       = meta.Ip;
            dev.LastKnownIsp      = meta.Isp;
            dev.LastKnownTimezone = meta.Timezone;
            dev.LastSeenUtc       = DateTimeOffset.UtcNow;

            assignedProfile.LastPublicIp = meta.Ip;
            assignedProfile.LastIsp      = meta.Isp;
            assignedProfile.LastTimezone = meta.Timezone;
            assignedProfile.IsHealthy    = true;
            if (forceRotate || assignedProfile.LastRotatedUtc is null)
                assignedProfile.LastRotatedUtc = DateTimeOffset.UtcNow;

            db.IpHistory.Add(new IpHistoryEntity
            {
                DeviceSerial = serial,
                Ip           = meta.Ip,
                Asn          = meta.Asn,
                Isp          = meta.Isp,
                LatencyMs    = meta.LatencyMs,
                WasVerified  = true,
                TimestampUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);

            // Restore Actor workflow / update telemetry AFTER HardKillSwitch has been safely released
            if (forceRotate && targetActor is not null)
                targetActor.CompleteExternalIpRotation(true, meta.Ip, meta.LatencyMs);
            else if (targetActor is not null)
                targetActor.UpdateNetworkTelemetry(meta.Ip, meta.LatencyMs);

            // 6. Auto-sync phone Timezone to match Fake IP
            if ((_shellExecutorOverride is not null || adb is not null) && !string.IsNullOrWhiteSpace(meta.Timezone))
            {
                string safeTz = new string(meta.Timezone.Where(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '+').ToArray());
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var tzCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        await ExecuteShellIfAvailableAsync(
                            serial,
                            $"cmd alarm set-timezone {safeTz}; setprop persist.sys.timezone {safeTz}",
                            tzCts.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log.LogDebug(ex, "[{S}] Non-fatal timezone sync warning.", serial);
                    }
                });
            }

            return new NetworkApplyResult(
                true, serial, dev.NetworkMode, meta.Ip, meta.Isp, meta.Timezone, meta.LatencyMs,
                $"Đã Fake IP thành công: {meta.Ip} ({meta.Isp}) · Múi giờ: {meta.Timezone}");
        }
        catch (Exception ex)
        {
            // On silent background telemetry poll, tolerate 1 transient network timeout (NEVER tolerate ASN/Hosting rejection!)
            bool isAsnOrHostingRejection = ex is InvalidOperationException;
            if (isBackgroundPoll && !forceRotate && !isAsnOrHostingRejection && !string.IsNullOrEmpty(dev.LastKnownIp))
            {
                int fails = _bgFailCounts.AddOrUpdate(serial, 1, (_, prev) => prev + 1);
                if (fails < 2)
                {
                    _log.LogDebug(ex, "[{S}] Transient background IP probe timeout (#{N}) — keeping tunnel alive.", serial, fails);
                    return new NetworkApplyResult(
                        true, serial, dev.NetworkMode, dev.LastKnownIp, dev.LastKnownIsp ?? string.Empty,
                        dev.LastKnownTimezone ?? string.Empty, 0, "Đang giữ kết nối Proxy hiện tại");
                }
            }

            _log.LogWarning(ex, "[{S}] Proxy verification failed — engaging Hard Kill-Switch.", serial);
            EngageKillSwitch(serial, isAsnOrHostingRejection ? KillReason.AsnValidationFailed : KillReason.ProxyDisconnected);

            dev.LastKnownIp           = null;
            dev.LastKnownIsp          = null;
            assignedProfile.IsHealthy = false;
            await SaveFailureStateAsync(db, dev, assignedProfile, clearIp: true);

            if (forceRotate && targetActor is not null)
                targetActor.CompleteExternalIpRotation(false, string.Empty, 0);
            else if (targetActor is not null)
                targetActor.UpdateNetworkTelemetry(string.Empty, 0);

            if (ex is OperationCanceledException) throw;

            return new NetworkApplyResult(
                false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                $"Proxy bị chặn/lỗi ({ex.Message}) — Đã tự động KHÓA CỨNG HardKillSwitch!");
        }
    }

    private async Task SaveFailureStateAsync(
        BoxPhoneDbContext db,
        DeviceEntity dev,
        ProxyProfileEntity assignedProfile,
        bool clearIp)
    {
        if (clearIp)
        {
            dev.LastKnownIp  = null;
            dev.LastKnownIsp = null;
        }
        assignedProfile.IsHealthy = false;
        try
        {
            using var saveCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await db.SaveChangesAsync(saveCts.Token);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Non-fatal failure-state DB save warning.", dev.Serial);
        }
    }

    /// <summary>
    /// Ensures USB-only internet tunnel via <see cref="IDeviceNetworkBootstrapper"/>.
    /// Production default (<c>_allowUnrootedVpnFallback == false</c>): ONLY permits <see cref="RootTProxyBootstrapper"/>;
    /// NEVER silently installs or activates <c>sockstun.apk</c> if Root or TProxy fails.
    /// </summary>
    internal Task<bool> EnsureUsbCableTunnelAsync(AdbSmartSocketClient adb, string serial, CancellationToken ct)
        => EnsureUsbCableTunnelAsync(adb, serial, ct, _allowUnrootedVpnFallback);

    internal async Task<bool> EnsureUsbCableTunnelAsync(
        AdbSmartSocketClient adb, string serial, CancellationToken ct, bool allowVpnFallback)
    {
        var strategies = new List<IDeviceNetworkBootstrapper>(2)
        {
            new RootTProxyBootstrapper(adb, _log, KeepUnderlyingNetwork)
        };

        if (allowVpnFallback)
        {
#pragma warning disable CS0618 // Obsolete — explicit non-Production test opt-in only
            strategies.Add(new VpnApkBootstrapper(adb, _log));
#pragma warning restore CS0618
        }

        foreach (var strategy in strategies)
        {
            _log.LogDebug("[{S}] Trying network bootstrapper: {Strategy}", serial, strategy.StrategyName);
            bool ok = await strategy.EnsureTunnelAsync(serial, ct);
            if (ok)
            {
                _log.LogInformation("[{S}] Network tunnel active via {Strategy}.", serial, strategy.StrategyName);
                return true;
            }
        }

        _log.LogError(
            "[{S}] Network tunnel bootstrap FAILED (AllowVpnFallback={AllowFallback}) — keeping HardKillSwitch ENGAGED.",
            serial, allowVpnFallback);
        return false;
    }
}
