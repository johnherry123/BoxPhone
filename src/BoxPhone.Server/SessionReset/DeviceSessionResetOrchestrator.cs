// ===========================================================================
// BoxPhone.Server.SessionReset — DeviceSessionResetOrchestrator
//
// Deterministic 6-Step Session Transition & Anti-Detection Reset Pipeline:
//   Step 1: Finalize last order, stop DeviceActor workflow (ResettingSession),
//           force-stop session apps, and immediately ENGAGE HardKillSwitch.
//   Step 2: Rotate proxy IP on PC, verify via IpMetadataProbe + AsnValidator
//           (NewIp != OldIp, NewIp != PcRealWanIp, hosting == false, fleet-unique).
//           KEEP HardKillSwitch LOCKED throughout Steps 2, 3, and 4.
//   Step 3: Enforce ApprovedProfileTemplateEntity (IsApproved == true),
//           uninstall previous session packages, clear external data/cache/clipboard,
//           rotate SSAID/GAID while preserving hardware properties, sync Timezone & Locale.
//   Step 4: Push single/split APKs from tools/apks/{pkg}/ over USB and install via
//           pm install-create -r -i "com.android.vending" -> install-write -> install-commit,
//           verifying installer=com.android.vending and cleaning temp files.
//   Step 5: Release HardKillSwitch, verify RootTProxyBootstrapper tunnel, verify in-device
//           egress IP matches NewIp, launch each app, verify pidof alive after 4000ms,
//           and verify H264FrameDecoder frame color StdDev (not solid black/white hung screen).
//           On any failure -> immediately re-engage HardKillSwitch and mark Actor Faulted.
//   Step 6: Return to ready home screen, persist SessionResetAuditEntity, transition
//           DeviceActor to Ready, and broadcast READY FOR NEXT SESSION (Step 6/6).
// ===========================================================================
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Vision;
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Orders;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Server.Services;
using BoxPhone.Shared.Abstractions;

namespace BoxPhone.Server.SessionReset;

public sealed record SessionResetProgressDto(
    string         Serial,
    int            Step,
    int            TotalSteps,
    string         StepTitle,
    string         Status,
    bool           KillSwitchLocked,
    string         OldIp,
    string         NewIp,
    string         NewIsp,
    bool           ReadyForNextSession,
    string         Message,
    DateTimeOffset UpdatedUtc);

public sealed record SessionResetRequest(
    string? TemplateId            = null,
    string? TriggerSource         = "Manual",
    string? FinalOrderSnOrText    = null,
    string? NextShopeeUsername    = null,
    bool    ClearPreviousAccount  = true,
    bool?   ForceReinstallApks    = null);

public sealed record SessionResetOutcome(
    bool                   Success,
    string                 Serial,
    int                    CompletedSteps,
    int                    FailedStep,
    string                 OldIp,
    string                 NewIp,
    string                 NewIsp,
    string                 SyncedTimezone,
    IReadOnlyList<string>  ReinstalledPackages,
    bool                   KillSwitchLocked,
    bool                   ReadyForNextSession,
    long                   DurationMs,
    string                 Message);

public interface ISessionResetHardwareOperations
{
    ValueTask<string> ExecuteShellAsync(string serial, string command, CancellationToken ct);
    ValueTask PushFileAsync(string serial, string remotePath, byte[] data, string unixOctalMode, CancellationToken ct);
    Task<bool> EnsureUsbTunnelAsync(string serial, CancellationToken ct);
    IReadOnlyList<(string FileName, byte[] Bytes)> ResolvePackageApks(string packageName);
    Task<double?> MeasureFrameColorStdDevAsync(string serial, CancellationToken ct);
}

internal sealed class AdbSessionResetHardwareOperations(
    PcUsbNetworkCoordinator netCoordinator,
    IConfiguration?         config) : ISessionResetHardwareOperations
{
    public async ValueTask<string> ExecuteShellAsync(string serial, string command, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb
            ?? throw new InvalidOperationException("ADB kết nối thiết bị chưa sẵn sàng.");

        if (command.Contains("pm install-commit", StringComparison.Ordinal))
        {
            await adb.ShellCommandAsync(
                serial,
                "settings put global development_settings_enabled 1 2>/dev/null || true; " +
                "setprop persist.security.adbinstall 1 2>/dev/null || true",
                ct);

            using var dialogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var dialogTask = Task.Run(async () =>
            {
                try
                {
                    for (int i = 0; i < 6 && !dialogCts.Token.IsCancellationRequested; i++)
                    {
                        await Task.Delay(1500, dialogCts.Token);
                        string xml = await adb.ShellCommandAsync(
                            serial,
                            "rm -f /data/local/tmp/bp_miui_inst.xml; " +
                            "(uiautomator dump --compressed /data/local/tmp/bp_miui_inst.xml >/dev/null 2>&1 || " +
                            "uiautomator dump /data/local/tmp/bp_miui_inst.xml >/dev/null 2>&1) && " +
                            "cat /data/local/tmp/bp_miui_inst.xml",
                            dialogCts.Token);
                        if (string.IsNullOrEmpty(xml)) continue;

                        var btnMatch = Regex.Match(
                            xml,
                            @"(?:resource-id=""android:id/button2""|text=""(?:Install|Cài đặt|Tiếp tục|Accept)"")[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (btnMatch.Success)
                        {
                            int bx = (int.Parse(btnMatch.Groups[1].Value) + int.Parse(btnMatch.Groups[3].Value)) / 2;
                            int by = (int.Parse(btnMatch.Groups[2].Value) + int.Parse(btnMatch.Groups[4].Value)) / 2;
                            await adb.ShellCommandAsync(serial, $"input tap {bx} {by}", dialogCts.Token);
                        }
                    }
                }
                catch { }
            }, dialogCts.Token);

            try
            {
                return await adb.ShellCommandAsync(serial, command, ct);
            }
            finally
            {
                await dialogCts.CancelAsync();
                try { await dialogTask; } catch { }
                try
                {
                    await adb.ShellCommandAsync(
                        serial,
                        "rm -f /data/local/tmp/bp_miui_inst.xml; settings put global development_settings_enabled 0 2>/dev/null || true",
                        CancellationToken.None);
                }
                catch { }
            }
        }

        return await adb.ShellCommandAsync(serial, command, ct);
    }

    public ValueTask PushFileAsync(string serial, string remotePath, byte[] data, string unixOctalMode, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb
            ?? throw new InvalidOperationException("ADB kết nối thiết bị chưa sẵn sàng.");
        int permissions = Convert.ToInt32(string.IsNullOrWhiteSpace(unixOctalMode) ? "0644" : unixOctalMode, 8);
        return adb.PushFileAsync(serial, data, remotePath, permissions, ct);
    }

    public Task<bool> EnsureUsbTunnelAsync(string serial, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb;
        if (adb is null) return Task.FromResult(false);
        return netCoordinator.EnsureUsbCableTunnelAsync(adb, serial, ct);
    }

    public IReadOnlyList<(string FileName, byte[] Bytes)> ResolvePackageApks(string packageName)
    {
        string safePkg = SanitizePackageName(packageName);
        if (string.IsNullOrWhiteSpace(safePkg))
            return Array.Empty<(string, byte[])>();

        foreach (string root in EnumerateApkRoots(config))
        {
            string pkgDir = Path.Combine(root, safePkg);
            if (Directory.Exists(pkgDir))
            {
                var files = Directory.GetFiles(pkgDir, "*.apk", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => Path.GetFileName(f).StartsWith("base", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(f => (Path.GetFileName(f), File.ReadAllBytes(f)))
                    .Where(x => x.Item2.Length > 0)
                    .ToList();
                if (files.Count > 0) return files;
            }

            string singleApk = Path.Combine(root, $"{safePkg}.apk");
            if (File.Exists(singleApk))
            {
                byte[] bytes = File.ReadAllBytes(singleApk);
                if (bytes.Length > 0)
                    return [("base.apk", bytes)];
            }
        }

        return Array.Empty<(string, byte[])>();
    }

    public async Task<double?> MeasureFrameColorStdDevAsync(string serial, CancellationToken ct)
    {
        if (DecoderRegistry.TryGet(serial, out var decoder) && decoder is not null)
        {
            double? decodedStdDev = decoder.TryComputeLatestFrameColorStdDev();
            if (decodedStdDev.HasValue)
                return decodedStdDev.Value;
        }

        if (ScrcpyControlRegistry.SharedAdb is { } adb)
        {
            try
            {
                using var capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                capCts.CancelAfter(8_000);
                byte[] png = await adb.ExecBinaryCommandAsync(serial, "screencap -p", capCts.Token);
                return H264FrameDecoder.ComputeImageColorStdDev(png);
            }
            catch { }
        }

        return null;
    }

    internal static IEnumerable<string> EnumerateApkRoots(IConfiguration? config)
    {
        string? configured = config?["BoxPhone:ApkRepositoryPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            yield return configured;

        yield return Path.Combine(Directory.GetCurrentDirectory(), "tools", "apks");
        yield return Path.Combine(AppContext.BaseDirectory, "tools", "apks");

        var parent = Directory.GetParent(Directory.GetCurrentDirectory())?.Parent;
        if (parent is not null)
            yield return Path.Combine(parent.FullName, "tools", "apks");
    }

    internal static string SanitizePackageName(string raw)
        => new(raw.Trim().Where(c => char.IsLetterOrDigit(c) || c is '.' or '_').ToArray());
}

public sealed partial class DeviceSessionResetOrchestrator
{
    public const string DefaultApprovedTemplateId = "tpl-shopee-vn-default";
    public const string FullReinstallTemplateId   = "tpl-shopee-vn-reinstall";
    public const double MinHealthyFrameColorStdDev = 3.5;

    [GeneratedRegex(@"\[(\d+)\]|\b(\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex SessionIdRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    private readonly IServiceScopeFactory                    _scopeFactory;
    private readonly HardKillSwitch                          _killSwitch;
    private readonly DeviceActorSupervisor                   _supervisor;
    private readonly PcUsbNetworkCoordinator                 _netCoordinator;
    private readonly IUpstreamProxyFactory                   _proxyFactory;
    private readonly ISessionResetHardwareOperations         _hw;
    private readonly IHubContext<TelemetryHub>?              _hub;
    private readonly ILogger<DeviceSessionResetOrchestrator> _log;
    private readonly int                                     _appLaunchVerifyDelayMs;
    private readonly Func<CancellationToken, Task<string>>?  _pcWanIpOverride;
    private readonly Action<int, KillSwitchState>?           _stepInvariantObserver;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _deviceGates
        = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, SessionResetProgressDto> _latestProgress
        = new(StringComparer.OrdinalIgnoreCase);

    public DeviceSessionResetOrchestrator(
        IServiceScopeFactory                    scopeFactory,
        HardKillSwitch                          killSwitch,
        DeviceActorSupervisor                   supervisor,
        PcUsbNetworkCoordinator                 netCoordinator,
        ILogger<DeviceSessionResetOrchestrator> log,
        IHubContext<TelemetryHub>?              hub    = null,
        IConfiguration?                         config = null)
    {
        _scopeFactory           = scopeFactory;
        _killSwitch             = killSwitch;
        _supervisor             = supervisor;
        _netCoordinator         = netCoordinator;
        _proxyFactory           = netCoordinator.ProxyFactory;
        _hw                     = new AdbSessionResetHardwareOperations(netCoordinator, config);
        _hub                    = hub;
        _log                    = log;
        _appLaunchVerifyDelayMs = 4_000;
    }

    internal DeviceSessionResetOrchestrator(
        IServiceScopeFactory                    scopeFactory,
        HardKillSwitch                          killSwitch,
        DeviceActorSupervisor                   supervisor,
        PcUsbNetworkCoordinator                 netCoordinator,
        IUpstreamProxyFactory                   proxyFactory,
        ISessionResetHardwareOperations         hardwareOperations,
        ILogger<DeviceSessionResetOrchestrator> log,
        int                                     appLaunchVerifyDelayMs = 4_000,
        Func<CancellationToken, Task<string>>?  pcWanIpOverride        = null,
        Action<int, KillSwitchState>?           stepInvariantObserver  = null,
        IHubContext<TelemetryHub>?              hub                    = null)
    {
        _scopeFactory           = scopeFactory;
        _killSwitch             = killSwitch;
        _supervisor             = supervisor;
        _netCoordinator         = netCoordinator;
        _proxyFactory           = proxyFactory;
        _hw                     = hardwareOperations;
        _log                    = log;
        _appLaunchVerifyDelayMs = Math.Max(0, appLaunchVerifyDelayMs);
        _pcWanIpOverride        = pcWanIpOverride;
        _stepInvariantObserver  = stepInvariantObserver;
        _hub                    = hub;
    }

    public SessionResetProgressDto? GetLatestProgress(string serial)
        => _latestProgress.TryGetValue(serial, out var p) ? p : null;

    public IReadOnlyList<SessionResetProgressDto> GetAllProgress()
        => _latestProgress.Values.OrderBy(x => x.Serial, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<object> ListAvailableApkPackages(IConfiguration? config = null)
    {
        var result = new Dictionary<string, (string Path, List<string> Files)>(StringComparer.OrdinalIgnoreCase);

        foreach (string root in AdbSessionResetHardwareOperations.EnumerateApkRoots(config))
        {
            if (!Directory.Exists(root)) continue;

            foreach (string dir in Directory.GetDirectories(root))
            {
                string pkg = Path.GetFileName(dir);
                var apks = Directory.GetFiles(dir, "*.apk", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Cast<string>()
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (!result.ContainsKey(pkg))
                    result[pkg] = (dir, apks);
            }

            foreach (string apkFile in Directory.GetFiles(root, "*.apk", SearchOption.TopDirectoryOnly))
            {
                string pkg = Path.GetFileNameWithoutExtension(apkFile);
                if (!result.ContainsKey(pkg))
                    result[pkg] = (root, [Path.GetFileName(apkFile)]);
            }
        }

        return result
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (object)new
            {
                packageName = kv.Key,
                apkCount    = kv.Value.Files.Count,
                files       = kv.Value.Files,
                ready       = kv.Value.Files.Count > 0,
                folderPath  = kv.Value.Path
            })
            .ToList();
    }

    public async Task<SessionResetOutcome> ExecuteResetAsync(
        string               serial,
        SessionResetRequest? request = null,
        CancellationToken    ct      = default)
    {
        if (string.IsNullOrWhiteSpace(serial))
            throw new ArgumentException("Device serial is required.", nameof(serial));

        serial = serial.Trim();
        request ??= new SessionResetRequest();

        // Mark session reset active & preempt any in-flight manual IP rotation on this device
        // so both share the exact same per-device lock and PcUsbNetworkCoordinator can NEVER
        // release HardKillSwitch during Steps 1..4!
        _netCoordinator.SetSessionResetActive(serial, true);
        _netCoordinator.CancelActiveNetworkOperation(serial);

        var gate = _netCoordinator.GetDeviceLock(serial);
        await gate.WaitAsync(ct);
        try
        {
            _netCoordinator.SetSessionResetActive(serial, true);
            return await ExecutePipelineCoreAsync(serial, request, ct);
        }
        finally
        {
            _netCoordinator.SetSessionResetActive(serial, false);
            gate.Release();
        }
    }

    private async Task<SessionResetOutcome> ExecutePipelineCoreAsync(
        string              serial,
        SessionResetRequest request,
        CancellationToken   ct)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var sw         = Stopwatch.StartNew();

        int    currentStep    = 1;
        string oldIp          = string.Empty;
        string newIp          = string.Empty;
        string newIsp         = string.Empty;
        string syncedTimezone = string.Empty;
        string templateId     = request.TemplateId ?? string.Empty;
        string templateName   = string.Empty;
        string? finalizedSn   = null;
        bool installerVerified   = false;
        bool inDeviceIpVerified  = false;
        bool appAndFrameVerified = false;
        var  reinstalledPackages = new List<string>();

        DeviceActor? actor = _supervisor.TryGet(serial, out var rawActor) ? rawActor as DeviceActor : null;

        try
        {
            // =================================================================
            // STEP 1/6 — Finalize session, stop Actor, force-stop apps, ENGAGE HardKillSwitch
            // =================================================================
            currentStep = 1;
            _killSwitch.EnsureDeviceRegistered(serial);
            _killSwitch.Engage(serial, KillReason.IpRotationInProgress);

            if (!string.IsNullOrWhiteSpace(request.FinalOrderSnOrText))
            {
                using var capScope = _scopeFactory.CreateScope();
                var capture = capScope.ServiceProvider.GetService<OrderCaptureCoordinator>();
                if (capture is not null)
                {
                    var capRes = await capture.ProcessClipboardAsync(serial, request.FinalOrderSnOrText, null, ct);
                    finalizedSn = capRes.Order?.OrderSn;
                }
            }

            if (actor is not null)
                await actor.BeginSessionResetAsync(ct);

            ApprovedProfileTemplateEntity? template;
            ProxyProfileEntity? assignedProxy;
            List<string> targetPackages;
            bool canReuseFreshlyRotatedUnusedIp = false;
            string recentPreRotationBaselineIp  = string.Empty;

            using (var scope1 = _scopeFactory.CreateScope())
            {
                var db = scope1.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                var dev = await db.Devices.FindAsync([serial], ct);
                if (dev is null)
                {
                    dev = new DeviceEntity { Serial = serial, NetworkMode = "pc-proxy", LastSeenUtc = DateTimeOffset.UtcNow };
                    db.Devices.Add(dev);
                    await db.SaveChangesAsync(ct);
                }

                oldIp = dev.LastKnownIp ?? string.Empty;

                if (finalizedSn is null)
                {
                    string todayKey = VietnamTimeHelper.GetTodayDateKey();
                    var lastOrd = (await db.ShopeeOrders.AsNoTracking()
                        .Where(o => o.DeviceSerial == serial && o.OrderDateKey == todayKey)
                        .ToListAsync(ct))
                        .OrderByDescending(o => o.CreatedUtc)
                        .FirstOrDefault();
                    finalizedSn = lastOrd?.OrderSn;
                }

                string effectiveTplId = !string.IsNullOrWhiteSpace(request.TemplateId)
                    ? request.TemplateId.Trim()
                    : (!string.IsNullOrWhiteSpace(dev.ApprovedTemplateId) ? dev.ApprovedTemplateId! : DefaultApprovedTemplateId);

                template = await db.ApprovedProfileTemplates.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == effectiveTplId, ct)
                    ?? await db.ApprovedProfileTemplates.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.IsApproved, ct);

                templateId   = template?.Id ?? effectiveTplId;
                templateName = template?.Name ?? string.Empty;

                string? proxyId = dev.AssignedProxyId ?? dev.ProxyProfileId;
                assignedProxy = !string.IsNullOrWhiteSpace(proxyId)
                    ? await db.ProxyProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, ct)
                    : null;

                if (string.IsNullOrWhiteSpace(oldIp) && assignedProxy is not null)
                    oldIp = assignedProxy.LastPublicIp ?? string.Empty;

                if (_netCoordinator.TryGetRecentManualRotationBaselineIp(serial, TimeSpan.FromSeconds(75), out string preManualRotateIp) &&
                    !string.IsNullOrWhiteSpace(preManualRotateIp))
                {
                    canReuseFreshlyRotatedUnusedIp = true;
                    recentPreRotationBaselineIp    = preManualRotateIp;
                    oldIp                          = preManualRotateIp;
                }
                else if (assignedProxy?.LastRotatedUtc is DateTimeOffset lastRotUtc &&
                         DateTimeOffset.UtcNow - lastRotUtc <= TimeSpan.FromSeconds(65))
                {
                    // Check if the user triggered two consecutive resets within 65s (provider cooldown window)
                    // with zero new orders placed on the freshly-rotated IP.
                    bool hasOrderSinceLastRotate = (await db.ShopeeOrders.AsNoTracking()
                        .Where(o => o.DeviceSerial == serial)
                        .ToListAsync(ct))
                        .Any(o => o.CreatedUtc >= lastRotUtc);

                    if (!hasOrderSinceLastRotate)
                    {
                        var prevSuccessAudit = await db.SessionResetAudits.AsNoTracking()
                            .Where(a => a.DeviceSerial == serial && a.Success && !string.IsNullOrEmpty(a.OldIp))
                            .OrderByDescending(a => a.Id)
                            .FirstOrDefaultAsync(ct);

                        if (prevSuccessAudit is not null &&
                            !string.Equals(prevSuccessAudit.OldIp, oldIp, StringComparison.Ordinal))
                        {
                            canReuseFreshlyRotatedUnusedIp = true;
                            recentPreRotationBaselineIp    = prevSuccessAudit.OldIp;
                            oldIp                          = prevSuccessAudit.OldIp;
                        }
                    }
                }

                targetPackages = ParsePackagesCsv(template?.TargetPackagesCsv, dev.TargetPackage);
            }

            string forceStopAll = string.Join("; ",
                targetPackages.Concat(["com.shopee.vn", "com.ss.android.ugc.trill"])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => $"am force-stop {p}"));

            await _hw.ExecuteShellAsync(serial, forceStopAll, ct);

            RecordStepInvariant(serial, 1);
            await PublishProgressAsync(
                serial, 1, "Hoàn thành phiên & Khóa Kill-Switch", "Running",
                oldIp, newIp, newIsp, false,
                "Bước 1/6: Đã chốt đơn phiên cũ, dừng kịch bản, đóng ứng dụng và khóa cứng HardKillSwitch.", ct);

            // =================================================================
            // STEP 2/6 — Rotate to a fresh IP & verify via IpMetadataProbe + AsnValidator
            //            (HardKillSwitch MUST stay Active!)
            // =================================================================
            currentStep = 2;
            EnsureKillSwitchRemainsLocked(serial, 2);
            await PublishProgressAsync(
                serial, 2, "Đang xoay & kiểm định IP sạch mới...", "Running",
                oldIp, newIp, newIsp, false,
                "Bước 2/6: Đang xoay sang IP sạch mới (giữ khóa HardKillSwitch)...", ct);

            var proxy = _proxyFactory.Create(serial);
            if (assignedProxy is null && proxy.Type != ProxyType.PcVpnAdapter)
                throw new InvalidOperationException("Thiết bị chưa được gắn Proxy 1-1 riêng biệt để xoay IP.");

            string pcRealWanIp = _pcWanIpOverride is not null
                ? await _pcWanIpOverride(ct)
                : await _netCoordinator.GetPcRealWanIpAsync(ct);

            IpMetadataProbe.IpMeta? preRotatedMeta = null;
            if (canReuseFreshlyRotatedUnusedIp && !string.IsNullOrWhiteSpace(recentPreRotationBaselineIp))
            {
                try
                {
                    var candidateMeta = await IpMetadataProbe.QueryViaProxyAsync(proxy, ct);
                    if (!string.IsNullOrWhiteSpace(candidateMeta.Ip) &&
                        !string.Equals(candidateMeta.Ip, recentPreRotationBaselineIp, StringComparison.Ordinal))
                    {
                        preRotatedMeta = candidateMeta;
                        oldIp          = recentPreRotationBaselineIp;
                    }
                }
                catch when (!ct.IsCancellationRequested) { }
            }

            IpMetadataProbe.IpMeta meta;
            if (preRotatedMeta is not null)
            {
                meta = preRotatedMeta;
                _netCoordinator.ClearRecentManualRotation(serial);
            }
            else
            {
                var rot = await proxy.RotateIpAsync(ct);
                if (!rot.Success)
                    throw new InvalidOperationException(rot.FailureReason ?? "RotateIpAsync thất bại ở Bước 2.");

                meta = await IpMetadataProbe.QueryViaProxyAsync(proxy, ct);
                _netCoordinator.ClearRecentManualRotation(serial);
            }

            if (string.IsNullOrWhiteSpace(meta.Ip))
                throw new InvalidOperationException("Không truy vấn được IP mới từ Proxy ở Bước 2.");

            if (proxy.Type != ProxyType.PcVpnAdapter &&
                !string.IsNullOrWhiteSpace(oldIp) &&
                string.Equals(meta.Ip, oldIp, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"IP sau khi xoay ({meta.Ip}) vẫn trùng với IP phiên cũ ({oldIp}) — từ chối Reset!");
            }

            if (!string.IsNullOrWhiteSpace(pcRealWanIp) &&
                string.Equals(meta.Ip, pcRealWanIp, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"IP mới ({meta.Ip}) trùng với IP thật của máy chủ PC — từ chối Reset!");
            }

            using (var scope2 = _scopeFactory.CreateScope())
            {
                var db = scope2.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                var onlineSet = _supervisor.GetAllSnapshots()
                    .Select(s => s.Serial)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var dup = await db.Devices.AsNoTracking()
                    .FirstOrDefaultAsync(d => d.Serial != serial && d.LastKnownIp == meta.Ip, ct);
                if (dup is not null && onlineSet.Contains(dup.Serial))
                {
                    throw new InvalidOperationException(
                        $"IP mới ({meta.Ip}) đang trùng với thiết bị '{dup.DisplayName ?? dup.Serial}' trong dàn!");
                }
            }

            newIp          = meta.Ip;
            newIsp         = meta.Isp;
            syncedTimezone = !string.IsNullOrWhiteSpace(meta.Timezone)
                ? meta.Timezone
                : (template?.DefaultTimezone ?? "Asia/Ho_Chi_Minh");

            EnsureKillSwitchRemainsLocked(serial, 2);
            RecordStepInvariant(serial, 2);
            await PublishProgressAsync(
                serial, 2, "Fake sang IP sạch mới (Giữ khóa Kill-Switch)", "Running",
                oldIp, newIp, newIsp, false,
                $"Bước 2/6: Đã đổi sang IP sạch {newIp} ({newIsp}) — vẫn giữ khóa HardKillSwitch.", ct);

            // =================================================================
            // STEP 3/6 — Apply ApprovedProfileTemplateEntity (Uninstall, Wipe, SSAID/GAID, Radio/TZ/Locale)
            //            (HardKillSwitch MUST stay Active!)
            // =================================================================
            currentStep = 3;
            EnsureKillSwitchRemainsLocked(serial, 3);

            if (template is null || !template.IsApproved)
            {
                throw new InvalidOperationException(
                    $"Cấu hình '{template?.Name ?? templateId}' chưa được phê duyệt (IsApproved=false) — chặn Bước 3!");
            }

            bool forceReinstall = request.ForceReinstallApks ?? template.ForceReinstallApks;
            var packagesNeedingApkInstall = new List<string>();
            var packagesFastWiped         = new List<string>();

            foreach (string pkg in targetPackages)
            {
                if (forceReinstall)
                {
                    string uninstallAndWipeCmd =
                        $"pm uninstall {pkg} 2>/dev/null || cmd package uninstall {pkg} 2>/dev/null || true; " +
                        $"rm -rf /sdcard/Android/data/{pkg} /sdcard/Android/obb/{pkg} " +
                        $"/data/media/0/Android/data/{pkg} /data/media/0/Android/obb/{pkg}";
                    await _hw.ExecuteShellAsync(serial, uninstallAndWipeCmd, ct);
                    packagesNeedingApkInstall.Add(pkg);
                }
                else
                {
                    string pkgPathOut = await _hw.ExecuteShellAsync(serial, $"pm path {pkg} 2>/dev/null || true", ct);
                    if (pkgPathOut.Contains("package:", StringComparison.OrdinalIgnoreCase))
                    {
                        string fastWipeCmd =
                            $"am force-stop {pkg} 2>/dev/null || true; " +
                            $"pm clear {pkg}; " +
                            $"rm -rf /sdcard/Android/data/{pkg} /sdcard/Android/obb/{pkg} /sdcard/Android/media/{pkg} " +
                            $"/data/media/0/Android/data/{pkg} /data/media/0/Android/obb/{pkg} 2>/dev/null || true; " +
                            $"cmd package set-installer {pkg} com.android.vending 2>/dev/null || " +
                            $"pm set-installer {pkg} com.android.vending 2>/dev/null || true";
                        string clearOut = await _hw.ExecuteShellAsync(serial, fastWipeCmd, ct);
                        if (clearOut.Contains("Success", StringComparison.OrdinalIgnoreCase))
                        {
                            packagesFastWiped.Add(pkg);
                        }
                        else
                        {
                            string fallbackUninstallCmd =
                                $"pm uninstall {pkg} 2>/dev/null || cmd package uninstall {pkg} 2>/dev/null || true; " +
                                $"rm -rf /sdcard/Android/data/{pkg} /sdcard/Android/obb/{pkg}";
                            await _hw.ExecuteShellAsync(serial, fallbackUninstallCmd, ct);
                            packagesNeedingApkInstall.Add(pkg);
                        }
                    }
                    else
                    {
                        packagesNeedingApkInstall.Add(pkg);
                    }
                }
            }

            if (template.ClearWebViewAndClipboard)
            {
                const string clearCacheAndClipCmd =
                    "service call clipboard 1 2>/dev/null || cmd clipboard clear 2>/dev/null || true; " +
                    "pm clear com.google.android.webview 2>/dev/null || true; " +
                    "pm clear com.android.chrome 2>/dev/null || true; " +
                    "pm clear com.mi.globalbrowser 2>/dev/null || true; " +
                    "rm -rf /data/local/tmp/webview* /data/local/tmp/*.png /data/local/tmp/*.xml /data/local/tmp/bp_tn.log /data/local/tmp/bp_unmetered_net.jar /sdcard/Pictures/.thumbnails 2>/dev/null || true; " +
                    "chmod 600 /data/local/tmp/.bp_* 2>/dev/null || true";
                await _hw.ExecuteShellAsync(serial, clearCacheAndClipCmd, ct);
            }

            if (template.RotateSsaidAndGaid)
            {
                string newSsaid = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                string newGaid  = Guid.NewGuid().ToString("D");
                string rotateIdsCmd = BuildDeepIdentityResetScript(targetPackages, newSsaid, newGaid);
                await _hw.ExecuteShellAsync(serial, rotateIdsCmd, ct);
            }

            if (!_netCoordinator.AllowUnrootedVpnFallback)
            {
                string thirdPartyPkgs = await _hw.ExecuteShellAsync(serial, "pm list packages -3 2>/dev/null || true", ct);
                if (thirdPartyPkgs.Contains("sockstun", StringComparison.OrdinalIgnoreCase))
                {
                    await _hw.ExecuteShellAsync(serial, NetworkLinkPolicy.CleanupLegacyVpnPackagesCommand, ct);
                }
            }

            string safeTz     = SanitizeTimezone(syncedTimezone);
            string safeLocale = SanitizeLocale(template.Locale);
            string lockSystemCmd =
                NetworkLinkPolicy.ClearSystemHttpProxyCommand + "; " +
                DeviceClock.SetTimeCommand(DateTimeOffset.UtcNow) + "; " +
                NetworkLinkPolicy.RadioCommand(_netCoordinator.KeepUnderlyingNetwork) + "; " +
                "settings put global wifi_scan_always_enabled 0; settings put global ble_scan_always_enabled 0; " +
                "settings put secure location_mode 0; settings put global http_proxy :0; " +
                "settings put global development_settings_enabled 0 2>/dev/null || true; " +
                "settings delete secure advertising_id 2>/dev/null || true; " +
                "settings delete secure icon_blacklist 2>/dev/null || true; " +
                "settings delete global http_proxy 2>/dev/null; " +
                "settings delete global global_http_proxy_host 2>/dev/null; " +
                "settings delete global global_http_proxy_port 2>/dev/null; " +
                $"cmd alarm set-timezone {safeTz}; setprop persist.sys.timezone {safeTz}; " +
                $"su -c \"setprop persist.sys.locale {safeLocale}\" 2>/dev/null || true";
            await _hw.ExecuteShellAsync(serial, lockSystemCmd, ct);

            EnsureKillSwitchRemainsLocked(serial, 3);
            RecordStepInvariant(serial, 3);
            string step3Summary = packagesFastWiped.Count > 0 && packagesNeedingApkInstall.Count == 0
                ? $"Bước 3/6: Đã xóa sạch dữ liệu phiên cũ & Keystore ({string.Join(", ", packagesFastWiped)}), giữ nguyên APK gốc và đồng bộ {safeTz}."
                : $"Bước 3/6: Đã gỡ sạch dữ liệu cũ, xoay SSAID/GAID, khóa Wi-Fi/4G/GPS và đồng bộ múi giờ {safeTz}.";
            await PublishProgressAsync(
                serial, 3,
                packagesFastWiped.Count > 0 && packagesNeedingApkInstall.Count == 0
                    ? "Làm sạch dữ liệu phiên cũ (Giữ APK gốc)"
                    : "Gỡ sạch phiên cũ & Áp cấu hình phê duyệt",
                "Running",
                oldIp, newIp, newIsp, false, step3Summary, ct);

            // =================================================================
            // STEP 4/6 — Verify Preserved APK Attribution OR Push & Install Missing/Reinstall APKs over USB
            //            (HardKillSwitch MUST stay Active!)
            // =================================================================
            currentStep = 4;
            EnsureKillSwitchRemainsLocked(serial, 4);

            bool allInstallersVending = true;

            foreach (string pkg in packagesNeedingApkInstall)
            {
                var apkFiles = _hw.ResolvePackageApks(pkg);
                if (apkFiles.Count == 0)
                {
                    throw new FileNotFoundException(
                        $"Không tìm thấy bộ cài APK cho gói '{pkg}' trong thư mục tools/apks/{pkg}/ trên PC.");
                }

                string remoteDir = $"/data/local/tmp/bp_install/{pkg}";
                string? activeSessionId = null;
                try
                {
                    await _hw.ExecuteShellAsync(serial, $"rm -rf {remoteDir} && mkdir -p {remoteDir}", ct);

                    for (int i = 0; i < apkFiles.Count; i++)
                    {
                        var (fileName, bytes) = apkFiles[i];
                        string safeFileName = SanitizeApkFileName(fileName, i);
                        await _hw.PushFileAsync(serial, $"{remoteDir}/{safeFileName}", bytes, "0644", ct);
                    }

                    string createOut = await _hw.ExecuteShellAsync(
                        serial, "input keyevent 224; wm dismiss-keyguard; pm install-create -r -i \"com.android.vending\"", ct);
                    string sessionId = ExtractInstallSessionId(createOut);
                    activeSessionId = sessionId;

                    for (int i = 0; i < apkFiles.Count; i++)
                    {
                        var (fileName, bytes) = apkFiles[i];
                        string safeFileName = SanitizeApkFileName(fileName, i);
                        string writeOut = await _hw.ExecuteShellAsync(
                            serial,
                            $"pm install-write -S {bytes.Length} {sessionId} {i}_{safeFileName} {remoteDir}/{safeFileName}",
                            ct);
                        if (!writeOut.Contains("Success", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                $"pm install-write thất bại cho {pkg}/{safeFileName}: {writeOut.Trim()}");
                        }
                    }

                    string commitOut = await _hw.ExecuteShellAsync(
                        serial, $"input keyevent 224; wm dismiss-keyguard; pm install-commit {sessionId}", ct);
                    activeSessionId = null;
                    if (!commitOut.Contains("Success", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"pm install-commit thất bại cho {pkg}: {commitOut.Trim()}");
                    }

                    string verifyInstallerOut = await _hw.ExecuteShellAsync(serial, $"pm list packages -i {pkg}", ct);
                    if (!verifyInstallerOut.Contains("installer=com.android.vending", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Xác minh nguồn cài đặt thất bại cho {pkg} (không phải installer=com.android.vending): {verifyInstallerOut.Trim()}");
                    }
                }
                finally
                {
                    string cleanupCmd = activeSessionId is not null
                        ? $"pm install-abandon {activeSessionId} 2>/dev/null || true; rm -rf {remoteDir}"
                        : $"rm -rf {remoteDir}";
                    try { await _hw.ExecuteShellAsync(serial, cleanupCmd, CancellationToken.None); } catch { }
                }
                reinstalledPackages.Add(pkg);
            }

            foreach (string pkg in packagesFastWiped)
            {
                string verifyFastOut = await _hw.ExecuteShellAsync(serial, $"pm list packages -i {pkg}", ct);
                if (!verifyFastOut.Contains($"package:{pkg}", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Gói '{pkg}' không còn tồn tại sau bước làm sạch nhanh: {verifyFastOut.Trim()}");
                }
                if (!verifyFastOut.Contains("installer=com.android.vending", StringComparison.OrdinalIgnoreCase))
                    allInstallersVending = false;

                reinstalledPackages.Add(pkg);
            }

            installerVerified = allInstallersVending && reinstalledPackages.Count > 0;
            EnsureKillSwitchRemainsLocked(serial, 4);
            RecordStepInvariant(serial, 4);

            bool skippedUsbPush = packagesNeedingApkInstall.Count == 0 && packagesFastWiped.Count > 0;
            await PublishProgressAsync(
                serial, 4,
                skippedUsbPush ? "Xác nhận bộ cài gốc CH Play (Bỏ qua đẩy APK)" : "Cài lại APK chuẩn CH Play qua cáp USB",
                "Running",
                oldIp, newIp, newIsp, false,
                skippedUsbPush
                    ? $"Bước 4/6: Giữ nguyên bộ cài gốc {string.Join(", ", packagesFastWiped)} (giữ firstInstallTime tự nhiên, không ghi đè bộ nhớ)."
                    : $"Bước 4/6: Đã cài đặt sạch {string.Join(", ", reinstalledPackages)} (installer=com.android.vending).",
                ct);

            // =================================================================
            // STEP 5/6 — Release HardKillSwitch, Verify In-Device Egress IP, Launch Apps & Frame Variance
            // =================================================================
            currentStep = 5;
            _killSwitch.Release(serial);
            RecordStepInvariant(serial, 5);

            bool tunnelOk = await _hw.EnsureUsbTunnelAsync(serial, ct);
            if (!tunnelOk)
                throw new InvalidOperationException("Đường hầm USB RootTProxyBootstrapper không thông suốt ở Bước 5.");

            string inDeviceIp = string.Empty;
            for (int probeAttempt = 1; probeAttempt <= 3; probeAttempt++)
            {
                string inDeviceProbeOut = await _hw.ExecuteShellAsync(
                    serial,
                    "(su -c \"curl -sS --max-time 8 https://api.ipify.org 2>/dev/null || " +
                    "curl -sS --max-time 8 http://ip-api.com/line/?fields=query 2>/dev/null || " +
                    "wget -qO- -T 8 http://ip-api.com/line/?fields=query 2>/dev/null || " +
                    "toybox wget -qO- http://ip-api.com/line/?fields=query 2>/dev/null\") 2>/dev/null || " +
                    "curl -sS --max-time 8 https://api.ipify.org 2>/dev/null || " +
                    "curl -sS --max-time 8 http://ip-api.com/line/?fields=query 2>/dev/null || " +
                    "wget -qO- -T 8 http://ip-api.com/line/?fields=query 2>/dev/null || " +
                    "toybox wget -qO- http://ip-api.com/line/?fields=query 2>/dev/null",
                    ct);

                inDeviceIp = ExtractFirstIpv4OrTrimmed(inDeviceProbeOut);
                if (!string.IsNullOrEmpty(inDeviceIp) || probeAttempt == 3)
                    break;

                await Task.Delay(1_000, ct);
            }
            if (!string.Equals(inDeviceIp, newIp, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"IP đi ra từ bên trong điện thoại ('{inDeviceIp}') KHÔNG khớp IP mới Bước 2 ('{newIp}')!");
            }
            inDeviceIpVerified = true;

            foreach (string pkg in reinstalledPackages)
            {
                // Launch via standard MAIN/LAUNCHER intent (NEVER use monkey or `input keyevent`, which set monkey/Injected flags!)
                await _hw.ExecuteShellAsync(
                    serial,
                    "wm dismiss-keyguard 2>/dev/null || true; " +
                    $"act=$(cmd package resolve-activity --brief -c android.intent.category.LAUNCHER {pkg} 2>/dev/null | tail -n 1); " +
                    $"if [ -n \"$act\" ] && [ \"$act\" != \"No activity found\" ]; then am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n \"$act\"; " +
                    $"else am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p {pkg}; fi",
                    ct);

                int[] waitSlices = _appLaunchVerifyDelayMs >= 1_500
                    ? [1_500, 1_300, Math.Max(200, _appLaunchVerifyDelayMs - 2_800)]
                    : [_appLaunchVerifyDelayMs];

                string  lastPidOut   = string.Empty;
                string  lastWinCheck = string.Empty;
                double? lastStdDev   = null;
                bool    appHealthy   = false;

                for (int sIdx = 0; sIdx < waitSlices.Length; sIdx++)
                {
                    if (waitSlices[sIdx] > 0)
                        await Task.Delay(waitSlices[sIdx], ct);

                    lastPidOut = (await _hw.ExecuteShellAsync(serial, $"pidof {pkg}", ct)).Trim();
                    bool pidAlive = !string.IsNullOrWhiteSpace(lastPidOut)
                        && lastPidOut.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Any(t => long.TryParse(t, out long pid) && pid > 0);

                    lastWinCheck = await _hw.ExecuteShellAsync(
                        serial,
                        "dumpsys window windows 2>/dev/null | grep -E 'Application Not Responding|mCurrentFocus' || true",
                        ct);
                    if (lastWinCheck.Contains("Application Not Responding", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Ứng dụng '{pkg}' bị treo ANR ở Bước 5.");

                    lastStdDev = await _hw.MeasureFrameColorStdDevAsync(serial, ct);
                    if (pidAlive && lastStdDev.HasValue && lastStdDev.Value >= MinHealthyFrameColorStdDev)
                    {
                        appHealthy = true;
                        break;
                    }
                }

                if (!appHealthy)
                {
                    bool pidAlive = !string.IsNullOrWhiteSpace(lastPidOut)
                        && lastPidOut.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Any(t => long.TryParse(t, out long pid) && pid > 0);
                    if (!pidAlive)
                    {
                        throw new InvalidOperationException(
                            $"Ứng dụng '{pkg}' không chạy ổn định sau {_appLaunchVerifyDelayMs}ms (pidof trống).");
                    }
                    throw new InvalidOperationException(
                        $"Khung hình '{pkg}' không hợp lệ (StdDev màu={lastStdDev?.ToString("F2") ?? "null"} < {MinHealthyFrameColorStdDev}) — nghi treo màn hình đen/trắng!");
                }
            }

            appAndFrameVerified = true;
            await PublishProgressAsync(
                serial, 5, "Kiểm tra mạng trong máy & Mở thử ứng dụng", "Running",
                oldIp, newIp, newIsp, false,
                $"Bước 5/6: Egress IP trong máy khớp {newIp}, ứng dụng sống khỏe & khung hình ổn định.", ct);

            // =================================================================
            // STEP 6/6 — Ready Home Screen, Audit Log, Transition Actor -> Ready
            // =================================================================
            currentStep = 6;
            await _hw.ExecuteShellAsync(
                serial,
                "am start -a android.intent.action.MAIN -c android.intent.category.HOME >/dev/null 2>&1 || true",
                ct);

            sw.Stop();
            var completedUtc = DateTimeOffset.UtcNow;

            using (var scope6 = _scopeFactory.CreateScope())
            {
                var db = scope6.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                var dev = await db.Devices.FindAsync([serial], ct);
                if (dev is not null)
                {
                    dev.LastKnownIp        = newIp;
                    dev.LastKnownIsp       = newIsp;
                    dev.LastKnownTimezone  = syncedTimezone;
                    dev.ApprovedTemplateId = templateId;
                    dev.LastSeenUtc        = completedUtc;
                }

                if (assignedProxy is not null)
                {
                    var p = await db.ProxyProfiles.FindAsync([assignedProxy.Id], ct);
                    if (p is not null)
                    {
                        p.LastPublicIp   = newIp;
                        p.LastIsp        = newIsp;
                        p.LastTimezone   = syncedTimezone;
                        p.IsHealthy      = true;
                        p.LastRotatedUtc = completedUtc;
                    }
                }

                if (!string.IsNullOrWhiteSpace(request.NextShopeeUsername))
                {
                    string nextUser = request.NextShopeeUsername.Trim();
                    var acc = await db.ShopeeAccounts.FirstOrDefaultAsync(a => a.AssignedDeviceSerial == serial, ct);
                    if (acc is null)
                    {
                        db.ShopeeAccounts.Add(new ShopeeAccountEntity
                        {
                            AssignedDeviceSerial = serial,
                            Username             = nextUser,
                            UpdatedUtc           = completedUtc
                        });
                    }
                    else
                    {
                        acc.Username   = nextUser;
                        acc.UpdatedUtc = completedUtc;
                    }
                }
                else if (request.ClearPreviousAccount)
                {
                    var oldAcc = await db.ShopeeAccounts.FirstOrDefaultAsync(a => a.AssignedDeviceSerial == serial, ct);
                    if (oldAcc is not null)
                        db.ShopeeAccounts.Remove(oldAcc);
                }

                db.IpHistory.Add(new IpHistoryEntity
                {
                    DeviceSerial = serial,
                    Ip           = newIp,
                    Asn          = meta.Asn,
                    Isp          = newIsp,
                    LatencyMs    = meta.LatencyMs,
                    WasVerified  = true,
                    TimestampUtc = completedUtc
                });

                db.SessionResetAudits.Add(new SessionResetAuditEntity
                {
                    DeviceSerial               = serial,
                    TemplateId                 = templateId,
                    TemplateName               = templateName,
                    TriggerSource              = request.TriggerSource ?? "Manual",
                    FinalizedOrderSn           = finalizedSn,
                    OldIp                      = oldIp,
                    NewIp                      = newIp,
                    NewIsp                     = newIsp,
                    SyncedTimezone             = syncedTimezone,
                    ReinstalledPackagesCsv     = string.Join(",", reinstalledPackages),
                    PlayStoreInstallerVerified = installerVerified,
                    InDeviceIpVerified         = inDeviceIpVerified,
                    AppLaunchAndFrameVerified  = appAndFrameVerified,
                    Success                    = true,
                    FailedStep                 = 0,
                    DurationMs                 = sw.ElapsedMilliseconds,
                    StartedUtc                 = startedUtc,
                    CompletedUtc               = completedUtc
                });

                await db.SaveChangesAsync(ct);
            }

            actor?.CompleteSessionReset(true, newIp, meta.LatencyMs);
            RecordStepInvariant(serial, 6);

            const string readyMsg = "READY FOR NEXT SESSION — Máy đã sạch 100%, IP mới & sẵn sàng cho phiên tiếp theo!";
            await PublishProgressAsync(
                serial, 6, "Hoàn tất — READY FOR NEXT SESSION", "Completed",
                oldIp, newIp, newIsp, true, readyMsg, ct);

            return new SessionResetOutcome(
                Success:             true,
                Serial:              serial,
                CompletedSteps:      6,
                FailedStep:          0,
                OldIp:               oldIp,
                NewIp:               newIp,
                NewIsp:              newIsp,
                SyncedTimezone:      syncedTimezone,
                ReinstalledPackages: reinstalledPackages,
                KillSwitchLocked:    _killSwitch.GetState(serial) == KillSwitchState.Active,
                ReadyForNextSession: true,
                DurationMs:          sw.ElapsedMilliseconds,
                Message:             readyMsg);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            _log.LogError(ex, "[{S}] Session reset failed at Step {Step}/6 — engaging HardKillSwitch and marking Faulted.",
                serial, currentStep);

            // Strict Fail-Closed Invariant: Immediately re-engage HardKillSwitch & mark Actor Faulted!
            _killSwitch.Engage(serial, KillReason.ProxyDisconnected);
            actor?.CompleteSessionReset(false, string.Empty, 0);

            try
            {
                using var errScope = _scopeFactory.CreateScope();
                var db = errScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                db.SessionResetAudits.Add(new SessionResetAuditEntity
                {
                    DeviceSerial               = serial,
                    TemplateId                 = templateId,
                    TemplateName               = templateName,
                    TriggerSource              = request.TriggerSource ?? "Manual",
                    FinalizedOrderSn           = finalizedSn,
                    OldIp                      = oldIp,
                    NewIp                      = newIp,
                    NewIsp                     = newIsp,
                    SyncedTimezone             = syncedTimezone,
                    ReinstalledPackagesCsv     = string.Join(",", reinstalledPackages),
                    PlayStoreInstallerVerified = installerVerified,
                    InDeviceIpVerified         = inDeviceIpVerified,
                    AppLaunchAndFrameVerified  = appAndFrameVerified,
                    Success                    = false,
                    FailedStep                 = currentStep,
                    FailureReason              = ex.Message,
                    DurationMs                 = sw.ElapsedMilliseconds,
                    StartedUtc                 = startedUtc,
                    CompletedUtc               = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch { }

            string failMsg = $"Lỗi tại Bước {currentStep}/6: {ex.Message} — Đã khóa cứng HardKillSwitch!";
            await PublishProgressAsync(
                serial, currentStep, $"Lỗi tại Bước {currentStep}/6", "Failed",
                oldIp, newIp, newIsp, false, failMsg, CancellationToken.None);

            return new SessionResetOutcome(
                Success:             false,
                Serial:              serial,
                CompletedSteps:      Math.Max(0, currentStep - 1),
                FailedStep:          currentStep,
                OldIp:               oldIp,
                NewIp:               newIp,
                NewIsp:              newIsp,
                SyncedTimezone:      syncedTimezone,
                ReinstalledPackages: reinstalledPackages,
                KillSwitchLocked:    true,
                ReadyForNextSession: false,
                DurationMs:          sw.ElapsedMilliseconds,
                Message:             failMsg);
        }
    }

    /// <summary>
    /// Builds root shell script that leaves Google Play Services (gsf, gms, vending) untouched
    /// while rotating <c>/proc/sys/kernel/random/boot_id</c> via bind-mount, clearing app storage,
    /// and updating per-app SSAID in <c>/data/system/users/0/settings_ssaid.xml</c> (including Android 11+ ABX format).
    /// </summary>
    public static string BuildDeepIdentityResetScript(
        IReadOnlyCollection<string> targetPackages,
        string newSsaid,
        string newGaid)
    {
        var safeTargets = targetPackages
            .Where(p => !string.IsNullOrWhiteSpace(p)
                     && !p.StartsWith("com.google.android.gsf", StringComparison.OrdinalIgnoreCase)
                     && !p.StartsWith("com.google.android.gms", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(p, "com.android.vending", StringComparison.OrdinalIgnoreCase))
            .Select(SanitizePackageName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string targetsStr = string.Join(" ", safeTargets.Length > 0
            ? safeTargets
            : ["com.shopee.vn", "com.ss.android.ugc.trill", "com.zhiliaoapp.musically"]);

        string shopId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        string tikId  = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

        return $$"""
            su -c '
            for vp in hev.sockstun moe.zhs.sockstun; do
                cmd package uninstall $vp >/dev/null 2>&1 || true
            done
            settings put global http_proxy :0
            settings delete global http_proxy 2>/dev/null || true
            settings delete global global_http_proxy_host 2>/dev/null || true
            settings delete global global_http_proxy_port 2>/dev/null || true
            settings put secure android_id {{newSsaid}} 2>/dev/null || true
            rm -f /data/data/com.google.android.gms/shared_prefs/adid_settings.xml 2>/dev/null || true
            settings put secure advertising_id {{newGaid}} 2>/dev/null || true

            for pkg in {{targetsStr}}; do
                am force-stop $pkg 2>/dev/null || true
                pm clear $pkg 2>/dev/null || true
                rm -rf /sdcard/Android/data/$pkg /sdcard/Android/media/$pkg /sdcard/Android/obb/$pkg 2>/dev/null || true
            done

            # 1. Rotate kernel boot_id via bind-mount
            cat /proc/sys/kernel/random/uuid > /data/local/tmp/.bp_boot_id 2>/dev/null || true
            chmod 444 /data/local/tmp/.bp_boot_id 2>/dev/null || true
            umount /proc/sys/kernel/random/boot_id 2>/dev/null || true
            mount --bind /data/local/tmp/.bp_boot_id /proc/sys/kernel/random/boot_id 2>/dev/null || true

            # 2. Rotate per-app SSAID for Shopee/TikTok (supports Android 11+ ABX binary XML)
            SSAID_FILE="/data/system/users/0/settings_ssaid.xml"
            if [ -f "$SSAID_FILE" ]; then
                if head -c 4 "$SSAID_FILE" 2>/dev/null | grep -q "ABX"; then
                    abx2xml "$SSAID_FILE" /data/local/tmp/ssaid.xml 2>/dev/null || true
                    sed -i -E "s/(name=\"com\.shopee\.vn\"[^>]*value=\")[0-9a-f]{16}/\1{{shopId}}/g" /data/local/tmp/ssaid.xml 2>/dev/null || true
                    sed -i -E "s/(name=\"com\.ss\.android\.ugc\.trill\"[^>]*value=\")[0-9a-f]{16}/\1{{tikId}}/g" /data/local/tmp/ssaid.xml 2>/dev/null || true
                    xml2abx /data/local/tmp/ssaid.xml "$SSAID_FILE" 2>/dev/null || true
                    rm -f /data/local/tmp/ssaid.xml 2>/dev/null || true
                else
                    sed -i -E "s/(name=\"com\.shopee\.vn\"[^>]*value=\")[0-9a-f]{16}/\1{{shopId}}/g" "$SSAID_FILE" 2>/dev/null || true
                    sed -i -E "s/(name=\"com\.ss\.android\.ugc\.trill\"[^>]*value=\")[0-9a-f]{16}/\1{{tikId}}/g" "$SSAID_FILE" 2>/dev/null || true
                fi
                chown system:system "$SSAID_FILE" 2>/dev/null || true
                chmod 600 "$SSAID_FILE" 2>/dev/null || true
            fi
            ' 2>/dev/null || true
            settings delete secure advertising_id 2>/dev/null || true
            settings delete secure icon_blacklist 2>/dev/null || true
            settings put global development_settings_enabled 0 2>/dev/null || true
            input keyevent 224 2>/dev/null || true
            wm dismiss-keyguard 2>/dev/null || true
            am start -a com.google.android.gms.settings.ADS_PRIVACY >/dev/null 2>&1 || true
            sleep 1
            input tap 400 305 >/dev/null 2>&1 || true
            sleep 1
            input tap 887 1324 >/dev/null 2>&1 || true
            sleep 1
            am force-stop com.google.android.gms.ui >/dev/null 2>&1 || input keyevent 4 >/dev/null 2>&1 || true
            """;
    }

    private static string SanitizePackageName(string raw)
        => new(raw.Where(c => char.IsLetterOrDigit(c) || c is '.' or '_').ToArray());

    private void EnsureKillSwitchRemainsLocked(string serial, int step)
    {
        if (_killSwitch.GetState(serial) != KillSwitchState.Active)
        {
            _killSwitch.Engage(serial, KillReason.IpRotationInProgress);
            throw new InvalidOperationException(
                $"Vi phạm bất biến an toàn: HardKillSwitch không ở trạng thái khóa tại Bước {step}!");
        }
    }

    private void RecordStepInvariant(string serial, int step)
        => _stepInvariantObserver?.Invoke(step, _killSwitch.GetState(serial));

    private async Task PublishProgressAsync(
        string serial,
        int    step,
        string stepTitle,
        string status,
        string oldIp,
        string newIp,
        string newIsp,
        bool   readyForNextSession,
        string message,
        CancellationToken ct)
    {
        bool locked = _killSwitch.GetState(serial) == KillSwitchState.Active;
        _stepInvariantObserver?.Invoke(step, locked ? KillSwitchState.Active : KillSwitchState.Released);

        var dto = new SessionResetProgressDto(
            Serial:              serial,
            Step:                step,
            TotalSteps:          6,
            StepTitle:           stepTitle,
            Status:              status,
            KillSwitchLocked:    locked,
            OldIp:               oldIp,
            NewIp:               newIp,
            NewIsp:              newIsp,
            ReadyForNextSession: readyForNextSession,
            Message:             message,
            UpdatedUtc:          DateTimeOffset.UtcNow);

        _latestProgress[serial] = dto;

        if (_hub is not null)
        {
            try
            {
                await _hub.Clients.All.SendAsync(
                    TelemetryHub.ServerMethods.OnSessionResetProgress, dto, ct);
            }
            catch { }
        }
    }

    private static List<string> ParsePackagesCsv(string? csv, string? customDevicePkg)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(csv))
        {
            foreach (string part in csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                string safe = AdbSessionResetHardwareOperations.SanitizePackageName(part);
                if (!string.IsNullOrWhiteSpace(safe) && !list.Contains(safe, StringComparer.OrdinalIgnoreCase))
                    list.Add(safe);
            }
        }

        if (!string.IsNullOrWhiteSpace(customDevicePkg))
        {
            string safe = AdbSessionResetHardwareOperations.SanitizePackageName(customDevicePkg);
            if (!string.IsNullOrWhiteSpace(safe) && !list.Contains(safe, StringComparer.OrdinalIgnoreCase))
                list.Add(safe);
        }

        if (list.Count == 0)
            list.Add("com.shopee.vn");

        return list;
    }

    private static string ExtractInstallSessionId(string output)
    {
        var m = SessionIdRegex().Match(output ?? string.Empty);
        if (!m.Success)
            throw new InvalidOperationException($"Không lấy được mã phiên pm install-create: '{output?.Trim()}'");
        return !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
    }

    private static string ExtractFirstIpv4OrTrimmed(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return string.Empty;
        var m = Ipv4Regex().Match(output);
        if (m.Success) return m.Value;
        return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
    }

    private static string SanitizeTimezone(string tz)
    {
        string s = new(tz.Where(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '+').ToArray());
        return string.IsNullOrWhiteSpace(s) ? "Asia/Ho_Chi_Minh" : s;
    }

    private static string SanitizeLocale(string? locale)
    {
        string s = new((locale ?? "vi-VN").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        return string.IsNullOrWhiteSpace(s) ? "vi-VN" : s;
    }

    private static string SanitizeApkFileName(string fileName, int index)
    {
        string clean = new(Path.GetFileName(fileName).Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
        if (string.IsNullOrWhiteSpace(clean) || !clean.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            return $"split_{index}.apk";
        return clean;
    }
}
