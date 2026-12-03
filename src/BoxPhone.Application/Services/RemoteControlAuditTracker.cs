// ===========================================================================
// BoxPhone.Application.Services — RemoteControlAuditTracker
//
// Structured, privacy-safe diagnostics & audit trail for remote Android
// control and Shopee authentication incidents:
//   • Tracks CorrelationId, DeviceSerial, ControlSessionId, operation timing,
//     connection/actor/workflow state, duplicate-input drops, lease blocks,
//     connection errors, reported codes (F00/F01/CAPTCHA), BoxPhone version,
//     Android version, and related Shopee app version.
//   • Strictly FORBIDS storing or logging OTP values, passwords, clipboard text,
//     cookies, session keys, or auth tokens.
// ===========================================================================
using System.Collections.Concurrent;
using System.Reflection;
using BoxPhone.Application.Auth;
using BoxPhone.Runtime.Actors;

namespace BoxPhone.Application.Services;

public sealed record ReportedControlIssue(
    string         Code,
    string         Source,
    string?        ControlSessionId,
    string?        CorrelationId,
    DateTimeOffset RecordedUtc);

public sealed record DeviceControlDiagnosticSnapshot(
    string                              DeviceSerial,
    string                              BoxPhoneVersion,
    string                              AndroidVersion,
    string                              RelatedAppVersion,
    string?                             LastCorrelationId,
    string?                             LastControlSessionId,
    int                                 ActiveControlSessions,
    string                              ConnectionState,
    string                              ActorState,
    string?                             ActiveWorkflowId,
    DateTimeOffset?                     LastOperationStartedUtc,
    DateTimeOffset?                     LastOperationEndedUtc,
    long                                DuplicateEventCount,
    long                                LeaseBlockedCount,
    long                                ConnectionErrorCount,
    string?                             LastConnectionError,
    IReadOnlyList<ReportedControlIssue> ReportedErrorCodes);

public sealed class RemoteControlAuditTracker
{
    public const int MaxReportedIssuesPerDevice = 25;

    private static readonly HashSet<string> AllowedReportedCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "F00", "F01", "F02", "D01", "M01", "M02",
        "CAPTCHA", "CAPTCHA_REQUIRED",
        "OTP_TIMEOUT", "OTP_FAILED", "OTP_EXPIRED", "OTP_INVALID",
        "SCREEN_FROZEN", "INPUT_ISSUE", "ACCOUNT_RESTRICTED", "HTTP_429"
    };

    private sealed class Entry
    {
        public string                 AndroidVersion          { get; set; } = "unknown";
        public string                 RelatedAppVersion       { get; set; } = "unknown";
        public string?                LastControlSessionId    { get; set; }
        public int                    ActiveControlSessions   { get; set; }
        public string                 ConnectionState         { get; set; } = "Unknown";
        public DateTimeOffset?        LastOperationStartedUtc { get; set; }
        public DateTimeOffset?        LastOperationEndedUtc   { get; set; }
        public long                   DuplicateEventCount     { get; set; }
        public long                   LeaseBlockedCount       { get; set; }
        public long                   ConnectionErrorCount    { get; set; }
        public string?                LastConnectionError     { get; set; }
        public List<ReportedControlIssue> ReportedIssues      { get; } = [];
    }

    public static string ResolveBoxPhoneVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(RemoteControlAuditTracker).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "1.0.0";
    }

    public static bool IsAllowedReportedCode(string? rawCode, out string normalized)
    {
        string candidate = (rawCode ?? string.Empty).Trim().ToUpperInvariant();
        if (AllowedReportedCodes.Contains(candidate))
        {
            normalized = candidate;
            return true;
        }
        normalized = string.Empty;
        return false;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<RemoteControlAuditTracker>  _log;
    private readonly string                              _boxPhoneVersion = ResolveBoxPhoneVersion();

    public RemoteControlAuditTracker(ILogger<RemoteControlAuditTracker> log)
        => _log = log;

    public void SetDeviceMetadata(string serial, string? androidVersion, string? relatedAppVersion, string? connectionState = null)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        string clean = serial.Trim();
        var e = _entries.GetOrAdd(clean, _ => new Entry());
        lock (e)
        {
            if (!string.IsNullOrWhiteSpace(androidVersion))
                e.AndroidVersion = androidVersion.Trim();
            if (!string.IsNullOrWhiteSpace(relatedAppVersion))
                e.RelatedAppVersion = relatedAppVersion.Trim();
            if (!string.IsNullOrWhiteSpace(connectionState))
                e.ConnectionState = connectionState.Trim();
        }
    }

    public void SetConnectionState(string serial, string connectionState, string? error = null)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        string clean = serial.Trim();
        var e = _entries.GetOrAdd(clean, _ => new Entry());
        lock (e)
        {
            e.ConnectionState = string.IsNullOrWhiteSpace(connectionState) ? "Unknown" : connectionState.Trim();
            if (!string.IsNullOrWhiteSpace(error))
            {
                e.ConnectionErrorCount++;
                e.LastConnectionError = error.Length > 200 ? error[..200] : error;
            }
        }
    }

    public string BeginControlSession(string serial, string controlSessionId, string source, string? correlationId = null)
    {
        string clean = serial.Trim();
        var e = _entries.GetOrAdd(clean, _ => new Entry());
        var now = DateTimeOffset.UtcNow;
        int active;
        lock (e)
        {
            e.ActiveControlSessions++;
            e.LastControlSessionId    = controlSessionId;
            e.LastOperationStartedUtc = now;
            e.ConnectionState         = "Streaming";
            active = e.ActiveControlSessions;
        }

        _log.LogInformation(
            "[RemoteCtl:{Serial}:{ControlSessionId}:Corr={CorrelationId}] Session started (Source={Source}, Active={Active}, BoxPhone={BoxVer}, Android={AndVer}, App={AppVer}).",
            clean, controlSessionId, correlationId ?? "-", source, active, _boxPhoneVersion, e.AndroidVersion, e.RelatedAppVersion);
        return controlSessionId;
    }

    public void EndControlSession(string serial, string controlSessionId, string reason, string? correlationId = null)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        string clean = serial.Trim();
        var e = _entries.GetOrAdd(clean, _ => new Entry());
        var now = DateTimeOffset.UtcNow;
        long dupCount;
        long leaseCount;
        int active;
        lock (e)
        {
            e.ActiveControlSessions = Math.Max(0, e.ActiveControlSessions - 1);
            e.LastOperationEndedUtc = now;
            if (e.ActiveControlSessions == 0 && e.ConnectionState == "Streaming")
                e.ConnectionState = "Ready";
            dupCount   = e.DuplicateEventCount;
            leaseCount = e.LeaseBlockedCount;
            active     = e.ActiveControlSessions;
        }

        _log.LogInformation(
            "[RemoteCtl:{Serial}:{ControlSessionId}:Corr={CorrelationId}] Session ended (Reason={Reason}, Remaining={Active}, DuplicateDropped={Dup}, LeaseBlocked={LeaseBlocked}).",
            clean, controlSessionId, correlationId ?? "-", reason, active, dupCount, leaseCount);
    }

    public void RecordOperation(
        string  serial,
        string  controlSessionId,
        string  operationName,
        bool    succeeded,
        string? correlationId = null,
        string? actorState    = null,
        string? workflowState = null,
        string? connectionErr = null)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        string clean = serial.Trim();
        var e = _entries.GetOrAdd(clean, _ => new Entry());
        var now = DateTimeOffset.UtcNow;
        lock (e)
        {
            e.LastControlSessionId    = controlSessionId;
            e.LastOperationStartedUtc ??= now;
            e.LastOperationEndedUtc   = now;
            if (!succeeded && !string.IsNullOrWhiteSpace(connectionErr))
            {
                e.ConnectionErrorCount++;
                e.LastConnectionError = connectionErr.Length > 200 ? connectionErr[..200] : connectionErr;
            }
        }

        _log.LogInformation(
            "[RemoteCtl:{Serial}:{ControlSessionId}:Corr={CorrelationId}] Op={Op} Ok={Ok} Actor={Actor} Workflow={Workflow}.",
            clean, controlSessionId, correlationId ?? "-", operationName, succeeded, actorState ?? "-", workflowState ?? "-");
    }

    public void RecordDuplicateDropped(string serial, string controlSessionId, string kind)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        var e = _entries.GetOrAdd(serial.Trim(), _ => new Entry());
        long count;
        lock (e) { count = ++e.DuplicateEventCount; }

        _log.LogDebug(
            "[RemoteCtl:{Serial}:{ControlSessionId}] Duplicate/stale input dropped (Kind={Kind}, TotalDuplicates={Total}).",
            serial.Trim(), controlSessionId, kind, count);
    }

    public void RecordLeaseBlocked(string serial, string controlSessionId)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        var e = _entries.GetOrAdd(serial.Trim(), _ => new Entry());
        lock (e) { e.LeaseBlockedCount++; }
    }

    public void RecordReportedIssue(string serial, string code, string source, string? controlSessionId = null, string? correlationId = null)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        string clean = serial.Trim();
        var e = _entries.GetOrAdd(clean, _ => new Entry());
        var item = new ReportedControlIssue(code, source, controlSessionId, correlationId, DateTimeOffset.UtcNow);
        lock (e)
        {
            e.ReportedIssues.Add(item);
            if (e.ReportedIssues.Count > MaxReportedIssuesPerDevice)
                e.ReportedIssues.RemoveRange(0, e.ReportedIssues.Count - MaxReportedIssuesPerDevice);
        }

        _log.LogWarning(
            "[RemoteCtl:{Serial}:{ControlSessionId}:Corr={CorrelationId}] Issue recorded: Code={Code}, Source={Source}, BoxPhone={BoxVer}, Android={AndVer}, App={AppVer}.",
            clean, controlSessionId ?? "-", correlationId ?? "-", code, source, _boxPhoneVersion, e.AndroidVersion, e.RelatedAppVersion);
    }

    public DeviceControlDiagnosticSnapshot GetSnapshot(
        string                    serial,
        DeviceActorSupervisor?    supervisor   = null,
        ShopeeAuthSessionManager? authSessions = null)
    {
        string clean = (serial ?? string.Empty).Trim();
        _entries.TryGetValue(clean, out var e);

        DeviceActorSnapshot? actorSnap = null;
        if (supervisor is not null && supervisor.TryGet(clean, out var actor) && actor is not null)
            actorSnap = actor.GetSnapshot();

        ShopeeAuthSessionSnapshot? authSnap = authSessions?.GetSnapshot(clean);

        if (e is null)
        {
            return new DeviceControlDiagnosticSnapshot(
                DeviceSerial:            clean,
                BoxPhoneVersion:         _boxPhoneVersion,
                AndroidVersion:          "unknown",
                RelatedAppVersion:       "unknown",
                LastCorrelationId:       authSnap?.CorrelationId,
                LastControlSessionId:    null,
                ActiveControlSessions:   0,
                ConnectionState:         actorSnap is null ? "Offline" : actorSnap.State.ToString(),
                ActorState:              actorSnap?.State.ToString() ?? "Offline",
                ActiveWorkflowId:        string.IsNullOrEmpty(actorSnap?.ActiveWorkflowId) ? null : actorSnap!.ActiveWorkflowId,
                LastOperationStartedUtc: null,
                LastOperationEndedUtc:   null,
                DuplicateEventCount:     0,
                LeaseBlockedCount:       0,
                ConnectionErrorCount:    0,
                LastConnectionError:     null,
                ReportedErrorCodes:      []);
        }

        lock (e)
        {
            return new DeviceControlDiagnosticSnapshot(
                DeviceSerial:            clean,
                BoxPhoneVersion:         _boxPhoneVersion,
                AndroidVersion:          e.AndroidVersion,
                RelatedAppVersion:       e.RelatedAppVersion,
                LastCorrelationId:       string.IsNullOrWhiteSpace(authSnap?.CorrelationId) ? null : authSnap!.CorrelationId,
                LastControlSessionId:    e.LastControlSessionId,
                ActiveControlSessions:   e.ActiveControlSessions,
                ConnectionState:         e.ConnectionState,
                ActorState:              actorSnap?.State.ToString() ?? "Offline",
                ActiveWorkflowId:        string.IsNullOrEmpty(actorSnap?.ActiveWorkflowId) ? null : actorSnap!.ActiveWorkflowId,
                LastOperationStartedUtc: e.LastOperationStartedUtc,
                LastOperationEndedUtc:   e.LastOperationEndedUtc,
                DuplicateEventCount:     e.DuplicateEventCount,
                LeaseBlockedCount:       e.LeaseBlockedCount,
                ConnectionErrorCount:    e.ConnectionErrorCount,
                LastConnectionError:     e.LastConnectionError,
                ReportedErrorCodes:      e.ReportedIssues.ToList());
        }
    }

    public bool PurgeDeviceDiagnostics(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        return _entries.TryRemove(serial.Trim(), out _);
    }
}
