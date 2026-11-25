// ===========================================================================
// BoxPhone.Server.Services — HardwareFleetWiring & PC-over-USB Network Engine
//
// Connects Layer 1 (Transport), Layer 2 (Networking), Layer 3 (Runtime),
// and Layer 4 (Server) for real physical USB BoxPhones:
//   • Auto-starts ADB daemon if needed & discovers both ready + unauthorized USB phones.
//   • Enforces strict WiFi=OFF & 4G=OFF on phones; routes 100% traffic from PC over USB
//     (dual reverse ports phone:10800 & phone:1080 → PC:108XX HTTP+SOCKS5+DNS bridge).
//   • Supports Direct PC Internet over USB ("pc-direct") and Per-Device Rotating/Static
//     Proxies on PC ("pc-proxy": SOCKS5 / HTTP / MKVN Reset Link + Auto-Rotate Cron).
//   • Automatically syncs Android Timezone to match verified Proxy/PC IP.
// ===========================================================================
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Tunnel;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Vision;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Transport;
using BoxPhone.Transport.Adb;
using BoxPhone.Transport.Port;
using BoxPhone.Transport.Scrcpy;

namespace BoxPhone.Server.Services;

/// <summary>
/// Live registry of active scrcpy control sockets, ADB client, and pending USB devices.
/// </summary>
public static class ScrcpyControlRegistry
{
    private static readonly ConcurrentDictionary<string, ScrcpyControlSocket> _controls = new();
    private static readonly ConcurrentDictionary<string, Func<(int Width, int Height)>> _screenSizes = new();
    private static readonly ConcurrentDictionary<string, string> _pendingUsb = new(); // serial → state ("unauthorized"|"offline")
    private static AdbSmartSocketClient? _sharedAdb;

    public static void SetSharedAdb(AdbSmartSocketClient adb) => _sharedAdb = adb;
    public static AdbSmartSocketClient? SharedAdb => _sharedAdb;

    public static void Register(string serial, ScrcpyControlSocket control, Func<(int Width, int Height)>? getScreenSize = null)
    {
        _controls[serial] = control;
        if (getScreenSize is not null) _screenSizes[serial] = getScreenSize;
    }

    public static void Unregister(string serial)
    {
        _controls.TryRemove(serial, out _);
        _screenSizes.TryRemove(serial, out _);
    }

    public static bool TryGet(string serial, out ScrcpyControlSocket? control) => _controls.TryGetValue(serial, out control);

    public static (int Width, int Height) GetScreenSize(string serial)
        => _screenSizes.TryGetValue(serial, out var fn) ? fn() : (440, 960);

    public static void UpdatePendingUsb(IEnumerable<(string Serial, string State)> allDevices)
    {
        _pendingUsb.Clear();
        foreach (var (serial, state) in allDevices)
        {
            if (!string.Equals(state, "device", StringComparison.OrdinalIgnoreCase))
                _pendingUsb[serial] = state;
        }
    }

    public static IReadOnlyList<object> GetPendingUsb()
        => _pendingUsb.Select(kv => (object)new { serial = kv.Key, state = kv.Value }).ToList();
}

internal sealed class ScrcpyHardwareInputSink(
    ScrcpyControlSocket control,
    Func<(int Width, int Height)> getDimensions) : IHardwareInputSink
{
    public ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default)
    {
        var (w, h) = getDimensions();
        return control.InjectTouchAsync(touch, w, h, ct);
    }

    public ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default)
        => control.InjectKeyAsync(key, ct);
}

/// <summary>
/// Strict Zero-Leak per-device <see cref="IUpstreamProxy"/> backed by SQLite.
/// NEVER falls back to the PC's raw WAN IP! If no Proxy is assigned to the device,
/// throws an explicit SocketException so 0 bytes can ever exit via the PC's real IP!
/// </summary>
public sealed class DynamicDeviceUpstreamProxy : IUpstreamProxy
{
    private readonly string               _serial;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILoggerFactory       _loggerFactory;

    private string?         _cachedKey;
    private IUpstreamProxy? _cachedProxy;

    public DynamicDeviceUpstreamProxy(
        string               serial,
        IServiceScopeFactory scopeFactory,
        ILoggerFactory       loggerFactory)
    {
        _serial        = serial;
        _scopeFactory  = scopeFactory;
        _loggerFactory = loggerFactory;
    }

    public ProxyType Type          => ResolveCurrent()?.Type ?? ProxyType.ExternalSocks5;
    public string    LocalBindIp   => "127.0.0.1";
    public int       LocalBindPort => 0;

    public ValueTask<Socket> ConnectUpstreamAsync(string targetHost, int targetPort, CancellationToken ct)
    {
        var proxy = ResolveCurrent();
        if (proxy is null)
            throw new SocketException((int)SocketError.NetworkUnreachable,
                $"[{_serial}] Zero-Leak Lock: Chưa gắn Proxy Fake IP — đã chặn để không lộ IP máy tính!");
        return proxy.ConnectUpstreamAsync(targetHost, targetPort, ct);
    }

    public ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        var proxy = ResolveCurrent();
        if (proxy is null)
            return ValueTask.FromResult(new IpRotationResult(
                false, string.Empty, string.Empty, string.Empty, string.Empty, false, 0, string.Empty,
                "Chưa gắn Proxy riêng — Vui lòng nạp Proxy để đổi IP!"));
        return proxy.RotateIpAsync(ct);
    }

    public ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        var proxy = ResolveCurrent();
        if (proxy is null) return ValueTask.FromResult(string.Empty);
        return proxy.GetCurrentPublicIpAsync(ct);
    }

    private IUpstreamProxy? ResolveCurrent()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db  = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var dev = db.Devices.AsNoTracking().FirstOrDefault(d => d.Serial == _serial);
            string? proxyId = dev?.AssignedProxyId ?? dev?.ProxyProfileId;

            if (!string.IsNullOrWhiteSpace(proxyId))
            {
                var p = db.ProxyProfiles.AsNoTracking().FirstOrDefault(x => x.Id == proxyId);
                if (p is not null)
                {
                    string key = $"{p.Id}|{p.Type}|{p.Host}|{p.Port}|{p.Username}|{p.Password}|{p.RotationUrl}|{p.ResetLinkUrl}|{p.LocalNicIp}";
                    if (_cachedProxy is not null && _cachedKey == key)
                        return _cachedProxy;

                    IUpstreamProxy built;
                    if (string.Equals(p.Type, "DcomHiLink", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(p.LocalNicIp))
                    {
                        built = new DcomHiLinkProxy(
                            _loggerFactory.CreateLogger<DcomHiLinkProxy>(),
                            new DcomHiLinkOptions(p.LocalNicIp));
                    }
                    else
                    {
                        bool preferHttp = string.Equals(p.Type, "ExternalHttp", StringComparison.OrdinalIgnoreCase);
                        var opts = new ExternalSocks5Options(
                            p.Host,
                            p.Port,
                            p.Username ?? string.Empty,
                            p.Password ?? string.Empty,
                            p.RotationUrl ?? p.ResetLinkUrl ?? string.Empty,
                            RotationWaitMs: 3_000,
                            MaxRotationRetries: 4,
                            RotationStabilizationMs: 2_000);
                        built = new SmartAutoUpstreamProxy(_loggerFactory, opts, preferHttp);
                    }

                    _cachedKey   = key;
                    _cachedProxy = built;
                    return built;
                }
            }
        }
        catch { }

        return null;
    }
}

/// <summary>
/// Central coordinator for Zero-App, Zero-Leak BoxPhone Proxy Networking:
///   • NEVER allows phone traffic to exit via the PC's real WAN IP!
///   • Supports two 100% Zero-App (no VPN flag!) physical modes:
///       1. "otg-lan"    — OTG Ethernet LAN adapter (WiFi=OFF, 4G=OFF) + USB Proxy Lock (127.0.0.1:10800)
///       2. "lan-bridge" — Local LAN link + strict USB Proxy Lock (127.0.0.1:10800) so 0 bytes ever exit via WiFi WAN!
///   • Verifies Proxy IP != PC Real WAN IP before releasing HardKillSwitch, and syncs Android Timezone.
/// </summary>
public sealed class PcUsbNetworkCoordinator
{
    private static readonly HttpClient DirectProbeHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly IServiceScopeFactory             _scopeFactory;
    private readonly ILoggerFactory                   _loggerFactory;
    private readonly HardKillSwitch                   _killSwitch;
    private readonly DeviceActorSupervisor            _supervisor;
    private readonly ILogger<PcUsbNetworkCoordinator> _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _deviceLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _bgFailCounts = new(StringComparer.OrdinalIgnoreCase);

    private string         _cachedPcWanIp   = string.Empty;
    private DateTimeOffset _cachedPcWanTime = DateTimeOffset.MinValue;

    public PcUsbNetworkCoordinator(
        IServiceScopeFactory             scopeFactory,
        ILoggerFactory                   loggerFactory,
        HardKillSwitch                   killSwitch,
        DeviceActorSupervisor            supervisor,
        ILogger<PcUsbNetworkCoordinator> log)
    {
        _scopeFactory  = scopeFactory;
        _loggerFactory = loggerFactory;
        _killSwitch    = killSwitch;
        _supervisor    = supervisor;
        _log           = log;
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

    private async Task<string> GetPcRealWanIpAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_cachedPcWanIp) &&
            DateTimeOffset.UtcNow - _cachedPcWanTime < TimeSpan.FromMinutes(5))
        {
            return _cachedPcWanIp;
        }
        try
        {
            var meta = await IpMetadataProbe.QueryDirectAsync(DirectProbeHttp, ct);
            if (!string.IsNullOrEmpty(meta.Ip))
            {
                _cachedPcWanIp   = meta.Ip;
                _cachedPcWanTime = DateTimeOffset.UtcNow;
            }
        }
        catch { }
        return _cachedPcWanIp;
    }

    public async Task<NetworkApplyResult> ApplyAndVerifyDeviceNetworkAsync(
        string serial,
        string? requestedMode    = null,
        bool    forceRotate      = false,
        CancellationToken ct     = default,
        bool    isBackgroundPoll = false)
    {
        var gate = _deviceLocks.GetOrAdd(serial, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await ApplyAndVerifyCoreAsync(serial, requestedMode, forceRotate, isBackgroundPoll, ct);
        }
        finally
        {
            gate.Release();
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
            dev = new DeviceEntity { Serial = serial, NetworkMode = requestedMode ?? "pc-proxy", LastSeenUtc = DateTimeOffset.UtcNow };
            db.Devices.Add(dev);
        }

        if (!string.IsNullOrWhiteSpace(requestedMode) && requestedMode is "otg-lan" or "lan-bridge" or "pc-proxy")
            dev.NetworkMode = requestedMode;
        else if (string.IsNullOrWhiteSpace(dev.NetworkMode) || string.Equals(dev.NetworkMode, "pc-direct", StringComparison.OrdinalIgnoreCase))
            dev.NetworkMode = "pc-proxy";

        // 1. Apply physical link setting on phone (skip redundant ADB shell on silent background poll)
        if (adb is not null && !isBackgroundPoll)
        {
            try
            {
                if (string.Equals(dev.NetworkMode, "lan-bridge", StringComparison.OrdinalIgnoreCase))
                {
                    await adb.ShellCommandAsync(
                        serial,
                        "svc data disable; cmd wifi set-wifi-enabled enabled 2>/dev/null; svc wifi enable; settings put global http_proxy 127.0.0.1:10800",
                        ct);
                }
                else if (string.Equals(dev.NetworkMode, "otg-lan", StringComparison.OrdinalIgnoreCase))
                {
                    string ethCheck = await adb.ShellCommandAsync(serial, "ip -4 addr show eth0 2>/dev/null", ct);
                    if (ethCheck.Contains("inet ", StringComparison.Ordinal))
                    {
                        await adb.ShellCommandAsync(
                            serial,
                            "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable; svc data disable; settings put global http_proxy 127.0.0.1:10800",
                            ct);
                    }
                    else
                    {
                        // No OTG-LAN adapter detected — auto-enable USB cable tunnel so phone isn't left offline
                        dev.NetworkMode = "pc-proxy";
                        await EnsureUsbCableTunnelAsync(adb, serial, ct);
                    }
                }
                else
                {
                    await EnsureUsbCableTunnelAsync(adb, serial, ct);
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "[{S}] Non-fatal shell warning applying physical link mode.", serial);
            }
        }

        // 2. STRICT 1-DEVICE = 1-UNIQUE-PROXY:
        //    • If this device's proxy is also claimed by another device, enforce exclusive 1:1 ownership.
        //    • Only auto-assign an UNUSED proxy from pool — NEVER share 1 proxy across multiple phones!
        var usedByOthers = (await db.Devices
            .Where(d => d.AssignedProxyId != null && d.Serial != serial)
            .Select(d => d.AssignedProxyId!)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(dev.AssignedProxyId) && usedByOthers.Contains(dev.AssignedProxyId))
        {
            // Another device already holds this proxy — detach here so 2 phones NEVER share 1 proxy!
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

        ProxyProfileEntity? assignedProfile = null;
        if (!string.IsNullOrWhiteSpace(dev.AssignedProxyId))
            assignedProfile = await db.ProxyProfiles.FindAsync([dev.AssignedProxyId], ct);

        // 3. STRICT ZERO-LEAK & ZERO-SHARED-IP INVARIANT:
        //    If NO dedicated Proxy is available for this phone, LOCK HardKillSwitch 100%!
        if (assignedProfile is null)
        {
            _killSwitch.Engage(serial, KillReason.ProxyDisconnected);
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
        var dynProxy = new DynamicDeviceUpstreamProxy(serial, _scopeFactory, _loggerFactory);

        // 4. If rotating IP via Reset Link (Proxy MKVN / Dcom), engage Kill-Switch during rotation
        if (forceRotate)
        {
            _killSwitch.Engage(serial, KillReason.IpRotationInProgress);
            var rot = await dynProxy.RotateIpAsync(ct);
            if (!rot.Success)
            {
                assignedProfile.IsHealthy = false;
                await db.SaveChangesAsync(ct);
                return new NetworkApplyResult(
                    false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                    rot.FailureReason ?? "Không thể xoay IP — Kill-Switch đang khóa cứng để chống lộ IP thật!");
            }
        }

        // 5. Verify Proxy outbound IP AND guarantee Proxy IP != PC Real WAN IP!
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

            if (!string.IsNullOrEmpty(pcRealWanIp) &&
                string.Equals(meta.Ip, pcRealWanIp, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"IP của Proxy ({meta.Ip}) trùng với IP thật của máy tính — Đã chặn ngay để chống lộ IP!");
            }

            // 5b. DUPLICATE PUBLIC IP COLLISION GUARD ACROSS MULTIPLE PHONES:
            //     Even if 2 different proxy profiles are entered, NEVER allow 2 online phones to exit with the same Public IP!
            var onlineSet = _supervisor.GetAllSnapshots().Select(s => s.Serial).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var collidingDevice = await db.Devices
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Serial != serial && d.LastKnownIp == meta.Ip, ct);

            if (collidingDevice is not null && onlineSet.Contains(collidingDevice.Serial))
            {
                string? rotUrl = assignedProfile.RotationUrl ?? assignedProfile.ResetLinkUrl;
                if (!forceRotate && !string.IsNullOrWhiteSpace(rotUrl))
                {
                    // Try rotating once automatically to obtain a unique IP
                    var autoRot = await dynProxy.RotateIpAsync(ct);
                    if (autoRot.Success && !string.Equals(autoRot.NewIp, meta.Ip, StringComparison.Ordinal))
                    {
                        meta = await IpMetadataProbe.QueryViaProxyAsync(dynProxy, probeCts.Token);
                        collidingDevice = await db.Devices
                            .AsNoTracking()
                            .FirstOrDefaultAsync(d => d.Serial != serial && d.LastKnownIp == meta.Ip, ct);
                    }
                }

                if (collidingDevice is not null && onlineSet.Contains(collidingDevice.Serial))
                {
                    _killSwitch.Engage(serial, KillReason.ProxyDisconnected);
                    dev.LastKnownIp = null;
                    await db.SaveChangesAsync(ct);
                    if (_supervisor.TryGet(serial, out var dupActor) && dupActor is DeviceActor caDup)
                        caDup.UpdateNetworkTelemetry(string.Empty, 0);

                    string otherLabel = collidingDevice.DisplayName ?? collidingDevice.Serial;
                    return new NetworkApplyResult(
                        false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                        $"Chặn trùng IP ({meta.Ip})! Địa chỉ này đang dùng trên máy '{otherLabel}' — Mỗi máy bắt buộc dùng 1 Proxy có IP riêng biệt!");
                }
            }

            _bgFailCounts[serial] = 0;

            // Proxy is verified 100% clean, distinct from PC IP, and unique across fleet → Release Kill-Switch!
            _killSwitch.Release(serial);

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

            if (_supervisor.TryGet(serial, out var actor) && actor is DeviceActor concreteActor)
                concreteActor.UpdateNetworkTelemetry(meta.Ip, meta.LatencyMs);

            // 6. Auto-sync phone Timezone to match Fake IP
            if (adb is not null && !string.IsNullOrWhiteSpace(meta.Timezone))
            {
                string safeTz = new string(meta.Timezone.Where(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '+').ToArray());
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await adb.ShellCommandAsync(
                            serial,
                            $"cmd alarm set-timezone {safeTz}; setprop persist.sys.timezone {safeTz}",
                            CancellationToken.None);
                    }
                    catch { }
                });
            }

            return new NetworkApplyResult(
                true, serial, dev.NetworkMode, meta.Ip, meta.Isp, meta.Timezone, meta.LatencyMs,
                $"Đã Fake IP thành công: {meta.Ip} ({meta.Isp}) · Múi giờ: {meta.Timezone}");
        }
        catch (Exception ex)
        {
            // On silent background telemetry poll, tolerate 1 transient proxy hiccup without dropping active sockets
            if (isBackgroundPoll && !string.IsNullOrEmpty(dev.LastKnownIp))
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
            _killSwitch.Engage(serial, KillReason.ProxyDisconnected);

            dev.LastKnownIp       = null;
            dev.LastKnownIsp      = null;
            assignedProfile.IsHealthy = false;
            await db.SaveChangesAsync(ct);

            if (_supervisor.TryGet(serial, out var actor) && actor is DeviceActor concreteActor)
                concreteActor.UpdateNetworkTelemetry(string.Empty, 0);

            return new NetworkApplyResult(
                false, serial, dev.NetworkMode, string.Empty, string.Empty, string.Empty, 0,
                $"Proxy lỗi ({ex.Message}) — Đã tự động KHÓA CỨNG để tuyệt đối không lộ IP máy tính!");
        }
    }

    /// <summary>
    /// Ensures USB-only internet tunnel (WiFi=OFF, 4G=OFF, global http_proxy=:0, tun0 UP via 127.0.0.1:1080)
    /// so Chrome, Shopee, TikTok &amp; all Android apps see a VALIDATED network without WiFi, SIM, or OTG-LAN.
    /// If tun0 is already up, completes in ~15ms without touching the screen!
    /// </summary>
    private async Task EnsureUsbCableTunnelAsync(AdbSmartSocketClient adb, string serial, CancellationToken ct)
    {
        const string ReadyMarker = "/data/local/tmp/.bp_usb_tun_v3";

        await adb.ShellCommandAsync(
            serial,
            "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable; svc data disable; settings put global http_proxy :0",
            ct);

        string checkOut = await adb.ShellCommandAsync(
            serial,
            $"ip addr show tun0 2>/dev/null; [ -f {ReadyMarker} ] && echo BP_TUN_V3_READY",
            ct);
        if (checkOut.Contains("inet ", StringComparison.Ordinal) &&
            !checkOut.Contains("fc00::", StringComparison.Ordinal) &&
            checkOut.Contains("BP_TUN_V3_READY", StringComparison.Ordinal))
        {
            return; // IPv4-only tun0 + UDP-in-TCP DNS mode active — zero UI touch!
        }

        // Ensure helper APK is installed if missing
        string pmOut = await adb.ShellCommandAsync(serial, "pm path hev.sockstun 2>/dev/null", ct);
        if (!pmOut.Contains("package:", StringComparison.Ordinal))
        {
            string[] apkCandidates =
            [
                Path.Combine(AppContext.BaseDirectory, "tools", "sockstun.apk"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "sockstun.apk"),
                Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "tools", "sockstun.apk"))
            ];
            string? apkPath = apkCandidates.FirstOrDefault(File.Exists);
            if (apkPath is not null)
            {
                byte[] apkBytes = await File.ReadAllBytesAsync(apkPath, ct);
                string remoteApk = $"/data/local/tmp/bp_st_{Guid.NewGuid():N}.apk";
                await adb.PushFileAsync(serial, apkBytes, remoteApk, 0x1A4, ct);
                await adb.ShellCommandAsync(serial, $"pm install -r -g {remoteApk}; rm -f {remoteApk}", ct);
            }
        }

        // Wake screen, grant ACTIVATE_VPN, and inspect SocksTun settings
        await adb.ShellCommandAsync(
            serial,
            "input keyevent 224; wm dismiss-keyguard; " +
            "appops set hev.sockstun ACTIVATE_VPN allow 2>/dev/null; " +
            "cmd appops set hev.sockstun ACTIVATE_VPN allow 2>/dev/null; " +
            "am start -n hev.sockstun/.MainActivity",
            ct);
        await Task.Delay(900, ct);

        string xml = await adb.ShellCommandAsync(
            serial,
            "uiautomator dump /data/local/tmp/bp_st.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_st.xml",
            ct);

        bool udpInTcpChecked = System.Text.RegularExpressions.Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/udp_in_tcp""[^>]*checked=""true""");
        bool ipv6Checked = System.Text.RegularExpressions.Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/ipv6""[^>]*checked=""true""");

        // Enforce BOTH: udp_in_tcp = TRUE and ipv6 = FALSE (so apps never hang on dead IPv6 routes!)
        if (!udpInTcpChecked || ipv6Checked)
        {
            var disableMatch = System.Text.RegularExpressions.Regex.Match(
                xml,
                @"text=""Disable""[^>]*resource-id=""hev\.sockstun:id/control""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (disableMatch.Success)
            {
                int dx = (int.Parse(disableMatch.Groups[1].Value) + int.Parse(disableMatch.Groups[3].Value)) / 2;
                int dy = (int.Parse(disableMatch.Groups[2].Value) + int.Parse(disableMatch.Groups[4].Value)) / 2;
                await adb.ShellCommandAsync(serial, $"input tap {dx} {dy}", ct);
                await Task.Delay(600, ct);
                xml = await adb.ShellCommandAsync(
                    serial,
                    "uiautomator dump /data/local/tmp/bp_st.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_st.xml",
                    ct);
            }

            var udpBoxMatch = System.Text.RegularExpressions.Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/udp_in_tcp""[^>]*checked=""false""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (udpBoxMatch.Success)
            {
                int ux = (int.Parse(udpBoxMatch.Groups[1].Value) + int.Parse(udpBoxMatch.Groups[3].Value)) / 2;
                int uy = (int.Parse(udpBoxMatch.Groups[2].Value) + int.Parse(udpBoxMatch.Groups[4].Value)) / 2;
                await adb.ShellCommandAsync(serial, $"input tap {ux} {uy}", ct);
                await Task.Delay(250, ct);
                udpInTcpChecked = true;
            }

            var ipv6BoxMatch = System.Text.RegularExpressions.Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/ipv6""[^>]*checked=""true""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (ipv6BoxMatch.Success)
            {
                int v6x = (int.Parse(ipv6BoxMatch.Groups[1].Value) + int.Parse(ipv6BoxMatch.Groups[3].Value)) / 2;
                int v6y = (int.Parse(ipv6BoxMatch.Groups[2].Value) + int.Parse(ipv6BoxMatch.Groups[4].Value)) / 2;
                await adb.ShellCommandAsync(serial, $"input tap {v6x} {v6y}", ct);
                await Task.Delay(250, ct);
                ipv6Checked = false;
            }

            var saveMatch = System.Text.RegularExpressions.Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/save""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (saveMatch.Success)
            {
                int sx = (int.Parse(saveMatch.Groups[1].Value) + int.Parse(saveMatch.Groups[3].Value)) / 2;
                int sy = (int.Parse(saveMatch.Groups[2].Value) + int.Parse(saveMatch.Groups[4].Value)) / 2;
                await adb.ShellCommandAsync(serial, $"input tap {sx} {sy}", ct);
                await Task.Delay(250, ct);
            }
        }

        // Tap Enable if tunnel is not yet enabled
        var enableMatch = System.Text.RegularExpressions.Regex.Match(
            xml,
            @"text=""Enable""[^>]*resource-id=""hev\.sockstun:id/control""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
        if (enableMatch.Success)
        {
            int cx = (int.Parse(enableMatch.Groups[1].Value) + int.Parse(enableMatch.Groups[3].Value)) / 2;
            int cy = (int.Parse(enableMatch.Groups[2].Value) + int.Parse(enableMatch.Groups[4].Value)) / 2;
            await adb.ShellCommandAsync(serial, $"input tap {cx} {cy}", ct);
            await Task.Delay(700, ct);

            string dlgXml = await adb.ShellCommandAsync(
                serial,
                "uiautomator dump /data/local/tmp/bp_vpn.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_vpn.xml",
                ct);
            var okMatch = System.Text.RegularExpressions.Regex.Match(
                dlgXml,
                @"resource-id=""android:id/button1""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (okMatch.Success)
            {
                int ox = (int.Parse(okMatch.Groups[1].Value) + int.Parse(okMatch.Groups[3].Value)) / 2;
                int oy = (int.Parse(okMatch.Groups[2].Value) + int.Parse(okMatch.Groups[4].Value)) / 2;
                await adb.ShellCommandAsync(serial, $"input tap {ox} {oy}", ct);
                await Task.Delay(600, ct);
            }
        }

        string verifyTun = await adb.ShellCommandAsync(serial, "ip addr show tun0 2>/dev/null", ct);
        if (verifyTun.Contains("inet ", StringComparison.Ordinal) &&
            !verifyTun.Contains("fc00::", StringComparison.Ordinal) &&
            udpInTcpChecked)
        {
            await adb.ShellCommandAsync(serial, $"touch {ReadyMarker}", ct);
        }

        await adb.ShellCommandAsync(serial, "input keyevent 4", ct);
        _log.LogInformation("[{S}] USB cable tunnel (IPv4-only tun0 + CMD=0x05 UDP-in-TCP → 127.0.0.1:1080) active.", serial);
    }
}

/// <summary>
/// Background cron worker for active proxy auto-rotation (e.g. 1 / 2 / 5 / 10 min intervals)
/// and periodic proxy drop detection.
/// </summary>
public sealed class ProxyAutoRotationService : BackgroundService
{
    private readonly IServiceScopeFactory              _scopeFactory;
    private readonly PcUsbNetworkCoordinator           _netCoordinator;
    private readonly DeviceActorSupervisor             _supervisor;
    private readonly ILogger<ProxyAutoRotationService> _log;

    public ProxyAutoRotationService(
        IServiceScopeFactory              scopeFactory,
        PcUsbNetworkCoordinator           netCoordinator,
        DeviceActorSupervisor             supervisor,
        ILogger<ProxyAutoRotationService> log)
    {
        _scopeFactory   = scopeFactory;
        _netCoordinator = netCoordinator;
        _supervisor     = supervisor;
        _log            = log;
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
        var onlineSerials = _supervisor.GetAllSnapshots().Select(s => s.Serial).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (onlineSerials.Count == 0) return;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        var activeProxyDevices = await db.Devices
            .AsNoTracking()
            .Where(d => d.AssignedProxyId != null)
            .ToListAsync(ct);

        foreach (var dev in activeProxyDevices)
        {
            if (!onlineSerials.Contains(dev.Serial)) continue;
            var profile = await db.ProxyProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == dev.AssignedProxyId, ct);
            if (profile is null) continue;

            string? rotUrl = profile.RotationUrl ?? profile.ResetLinkUrl;
            if (profile.AutoRotateMinutes > 0 && !string.IsNullOrWhiteSpace(rotUrl))
            {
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

            // Refresh live outbound IP telemetry silently every ~120s (zero ADB shell calls, resilient to transient timeouts)
            if (DateTimeOffset.UtcNow - dev.LastSeenUtc >= TimeSpan.FromSeconds(120))
            {
                await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                    dev.Serial, requestedMode: null, forceRotate: false, ct, isBackgroundPoll: true);
            }
        }
    }
}

/// <summary>
/// Full production <see cref="IDeviceTransportFactory"/> backed by raw TCP ADB + scrcpy-server.
/// </summary>
public sealed class RealDeviceTransportFactory : IDeviceTransportFactory, IAsyncDisposable
{
    private readonly ILogger<RealDeviceTransportFactory> _log;
    private readonly ILoggerFactory                      _loggerFactory;
    private readonly AdbSmartSocketClient                _adb;
    private readonly ReversePortManager                  _portMgr;
    private readonly HardKillSwitch                      _killSwitch;
    private readonly IUpstreamProxyFactory               _proxyFactory;
    private readonly IServiceScopeFactory                _scopeFactory;
    private readonly PcUsbNetworkCoordinator             _netCoordinator;
    private readonly Lazy<byte[]>                        _serverJar;
    private DateTimeOffset                               _lastAdbAutoStartAttempt = DateTimeOffset.MinValue;

    private readonly bool _disableNetworkIsolation;

    public RealDeviceTransportFactory(
        ILogger<RealDeviceTransportFactory> log,
        ILoggerFactory                      loggerFactory,
        HardKillSwitch                      killSwitch,
        IUpstreamProxyFactory               proxyFactory,
        IServiceScopeFactory                scopeFactory,
        PcUsbNetworkCoordinator             netCoordinator,
        IConfiguration                      config)
    {
        _log            = log;
        _loggerFactory  = loggerFactory;
        _killSwitch     = killSwitch;
        _proxyFactory   = proxyFactory;
        _scopeFactory   = scopeFactory;
        _netCoordinator = netCoordinator;
        _disableNetworkIsolation = config.GetValue<bool>("BoxPhone:DisableNetworkIsolation", false);

        string adbHost = config["BoxPhone:AdbHost"] ?? "127.0.0.1";
        int    adbPort = config.GetValue<int>("BoxPhone:AdbPort", 5037);

        _adb     = new AdbSmartSocketClient(loggerFactory.CreateLogger<AdbSmartSocketClient>(), adbHost, adbPort);
        _portMgr = new ReversePortManager(loggerFactory.CreateLogger<ReversePortManager>(), _adb);
        ScrcpyControlRegistry.SetSharedAdb(_adb);

        _serverJar = new Lazy<byte[]>(() => LoadScrcpyServerJar(config, _log));
    }

    public async ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct)
    {
        try
        {
            var fullList = await _adb.GetDeviceListAsync(ct);
            ScrcpyControlRegistry.UpdatePendingUsb(fullList);
            return fullList
                .Where(d => string.Equals(d.State, "device", StringComparison.Ordinal))
                .Select(d => d.Serial)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryAutoStartAdbDaemon();
            _log.LogDebug("ADB daemon not reachable yet: {Msg}", ex.Message);
            return Array.Empty<string>();
        }
    }

    private void TryAutoStartAdbDaemon()
    {
        if (DateTimeOffset.UtcNow - _lastAdbAutoStartAttempt < TimeSpan.FromSeconds(15)) return;
        _lastAdbAutoStartAttempt = DateTimeOffset.UtcNow;

        string? adbExe = FindAdbExecutable();
        if (adbExe is null) return;

        try
        {
            _log.LogInformation("Starting local ADB daemon via {AdbExe}...", adbExe);
            Process.Start(new ProcessStartInfo
            {
                FileName        = adbExe,
                Arguments       = "start-server",
                CreateNoWindow  = true,
                UseShellExecute = false
            });
        }
        catch { }
    }

    public static string? FindAdbExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetDir    = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetDir))
        {
            try
            {
                string? wg = Directory.GetFiles(wingetDir, "adb.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (wg is not null) return wg;
            }
            catch { }
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, "adb.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public async ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct)
    {
        // 1. Wake screen & keep display on over USB (network proxy settings applied by PcUsbNetworkCoordinator)
        try
        {
            string wakeCmd = "input keyevent 224; wm dismiss-keyguard; settings put system screen_off_timeout 1800000; svc power stayon usb";
            if (!_disableNetworkIsolation)
                wakeCmd += "; svc data disable";
            await _adb.ShellCommandAsync(serial, wakeCmd, ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Initial wake/radio shell non-fatal warning.", serial);
        }

        // 2. Query physical device dimensions & metadata via raw ADB socket
        var (width, height, model, _) = await _adb.GetDeviceInfoAsync(serial, ct);
        string manufacturer = "Android";
        try
        {
            string mfg = (await _adb.ShellCommandAsync(serial, "getprop ro.product.manufacturer", ct)).Trim();
            if (!string.IsNullOrWhiteSpace(mfg)) manufacturer = mfg;
        }
        catch { }

        // 3. Upsert device profile in SQLite WAL DB
        await UpsertDeviceInDbAsync(serial, model, manufacturer, width, height, ct);

        // 4. Connect transport (ADB handshake → reverse port 10800→108XX → push & start scrcpy-server)
        var prelimDescriptor = new DeviceDescriptor(serial, model, manufacturer, width, height, 10801);
        var transport = new DeviceTransportImpl(
            _loggerFactory.CreateLogger<DeviceTransportImpl>(),
            _adb,
            _portMgr,
            prelimDescriptor,
            _serverJar.Value);

        await transport.ConnectAsync(ct);

        int assignedPcPort = _portMgr.GetPort(serial) ?? 10801;

        // Also map phone:1080 → PC:assignedPcPort so SocksTun (hev.sockstun default 127.0.0.1:1080)
        // AND system http_proxy (127.0.0.1:10800) BOTH tunnel straight into this device's PC bridge!
        await _adb.SetupReversePortAsync(serial, 1080, assignedPcPort, ct);

        // 5. Start local Dual-Protocol (HTTP + SOCKS5 + DNS-over-TCP) Bridge on 127.0.0.1:<assignedPcPort>
        var upstreamProxy = _disableNetworkIsolation
            ? (IUpstreamProxy)new DirectPcUpstreamProxy()   // bypass Zero-Leak: use PC internet directly
            : _proxyFactory.Create(serial);
        var tunnelBridge  = new Socks5TunnelBridge(
            _loggerFactory.CreateLogger<Socks5TunnelBridge>(),
            upstreamProxy,
            _killSwitch,
            serial,
            assignedPcPort);

        await tunnelBridge.StartAsync(ct);

        // Activate & verify PC-over-USB network (Direct PC or Assigned Proxy + Timezone sync) in background
        if (!_disableNetworkIsolation)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(400, CancellationToken.None);
                    await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(serial, forceRotate: false, ct: CancellationToken.None);
                }
                catch { }
            });
        }
        else
        {
            // Network isolation disabled — release Kill-Switch immediately so SOCKS5 bridge can accept connections
            _killSwitch.Release(serial);
            _log.LogInformation("[{S}] Network isolation DISABLED — Kill-Switch RELEASED, phone keeps its own WiFi/4G internet.", serial);
        }

        // 6. Wire H.264 NAL fan-out: ScrcpyVideoSocket → H264FrameDecoder + VideoNalBroadcaster + Actor
        var decoderChannel = Channel.CreateBounded<H264NalUnit>(new BoundedChannelOptions(64)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        var actorChannel = Channel.CreateBounded<H264NalUnit>(new BoundedChannelOptions(32)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = true
        });

        var decoder = new H264FrameDecoder(
            _loggerFactory.CreateLogger<H264FrameDecoder>(),
            decoderChannel,
            serial);
        decoder.Start(ct);

        var broadcaster = new VideoNalBroadcaster();
        DecoderRegistry.Register(serial, decoder);
        VideoFrameRegistry.RegisterBroadcaster(serial, broadcaster);

        Func<(int Width, int Height)> getScreenSize = () =>
        {
            int vw = transport.VideoSocket?.Width  ?? width;
            int vh = transport.VideoSocket?.Height ?? height;
            return (vw > 0 ? vw : width, vh > 0 ? vh : height);
        };

        if (transport.ControlSocket is not null)
            ScrcpyControlRegistry.Register(serial, transport.ControlSocket, getScreenSize);

        var pumpCts  = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pumpTask = Task.Run(async () =>
        {
            try
            {
                if (transport.VideoSocket is null) return;
                await foreach (var nal in transport.VideoSocket.NalUnits.ReadAllAsync(pumpCts.Token))
                {
                    decoderChannel.Writer.TryWrite(nal);
                    broadcaster.Publish(nal);
                    actorChannel.Writer.TryWrite(nal);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[{S}] Video NAL pump stopped.", serial);
            }
            finally
            {
                decoderChannel.Writer.TryComplete();
                actorChannel.Writer.TryComplete();
                broadcaster.CompleteAll();
            }
        }, CancellationToken.None);

        var inputSink = new ScrcpyHardwareInputSink(
            transport.ControlSocket!,
            () =>
            {
                int vw = transport.VideoSocket?.Width  ?? width;
                int vh = transport.VideoSocket?.Height ?? height;
                return (vw > 0 ? vw : width, vh > 0 ? vh : height);
            });

        return new DeviceTransportAdapter(
            transport,
            inputSink,
            actorChannel.Reader,
            onDispose: async () =>
            {
                ScrcpyControlRegistry.Unregister(serial);
                VideoFrameRegistry.Unregister(serial);
                DecoderRegistry.Unregister(serial);

                await pumpCts.CancelAsync();
                try { await pumpTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                pumpCts.Dispose();

                await decoder.DisposeAsync();
                await tunnelBridge.StopAsync();
            });
    }

    private async Task UpsertDeviceInDbAsync(
        string serial, string model, string manufacturer, int width, int height, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var entity = await db.Devices.FindAsync([serial], ct);
            if (entity is null)
            {
                entity = new DeviceEntity
                {
                    Serial       = serial,
                    DisplayName  = model != "Unknown" ? model : serial,
                    Model        = model,
                    Manufacturer = manufacturer,
                    ScreenWidth  = width,
                    ScreenHeight = height,
                    NetworkMode  = "pc-proxy",
                    LastSeenUtc  = DateTimeOffset.UtcNow
                };
                db.Devices.Add(entity);
            }
            else
            {
                entity.Model        = model;
                entity.Manufacturer = manufacturer;
                entity.ScreenWidth  = width;
                entity.ScreenHeight = height;
                if (string.IsNullOrWhiteSpace(entity.NetworkMode) || entity.NetworkMode == "pc-direct")
                    entity.NetworkMode = "pc-proxy";
                entity.LastSeenUtc  = DateTimeOffset.UtcNow;
            }

            // Smart Proxy Autopilot: if pool has free proxies and device has none yet, assign 1:1
            if (string.IsNullOrWhiteSpace(entity.AssignedProxyId))
            {
                var usedIds = await db.Devices
                    .Where(d => d.AssignedProxyId != null && d.Serial != serial)
                    .Select(d => d.AssignedProxyId!)
                    .ToListAsync(ct);

                var freeProxy = await db.ProxyProfiles
                    .FirstOrDefaultAsync(p => !usedIds.Contains(p.Id), ct);

                if (freeProxy is not null)
                {
                    entity.AssignedProxyId = freeProxy.Id;
                    entity.ProxyProfileId  = freeProxy.Id;
                    entity.NetworkMode     = "pc-proxy";
                    _log.LogInformation("[{S}] Auto-assigned proxy {Host}:{Port} from pool.",
                        serial, freeProxy.Host, freeProxy.Port);
                }
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[{S}] Could not upsert DeviceEntity in SQLite.", serial);
        }
    }

    private static byte[] LoadScrcpyServerJar(IConfiguration config, ILogger log)
    {
        var candidates = new List<string>();

        string? configured = config["BoxPhone:ScrcpyServerPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            candidates.Add(configured);

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy-server"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy-server.jar"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "tools", "scrcpy-server"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "tools", "scrcpy-server.jar"));

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                candidates.Add(Path.Combine(dir, "scrcpy-server"));
                candidates.Add(Path.Combine(dir, "scrcpy-server.jar"));
            }
            catch { }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetDir    = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetDir))
        {
            try
            {
                foreach (string found in Directory.GetFiles(wingetDir, "scrcpy-server", SearchOption.AllDirectories))
                    candidates.Add(found);
            }
            catch { }
        }

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                byte[] bytes = File.ReadAllBytes(path);
                log.LogInformation("Loaded scrcpy-server binary ({Bytes} bytes) from {Path}", bytes.Length, path);
                return bytes;
            }
        }

        throw new FileNotFoundException(
            "scrcpy-server binary not found. Place scrcpy-server in tools/ or install scrcpy on PATH.");
    }

    public async ValueTask DisposeAsync() => await _adb.DisposeAsync();
}

/// <summary>
/// Creates hot-swappable <see cref="DynamicDeviceUpstreamProxy"/> instances per serial.
/// </summary>
public sealed class DatabaseUpstreamProxyFactory(
    IServiceScopeFactory scopeFactory,
    ILoggerFactory       loggerFactory) : IUpstreamProxyFactory
{
    public IUpstreamProxy Create(string deviceSerial)
        => new DynamicDeviceUpstreamProxy(deviceSerial, scopeFactory, loggerFactory);
}
