// ===========================================================================
// BoxPhone.Application.Auth — ShopeeAuthSessionManager
//
// Explicit per-device Shopee login / OTP session state machine & reliability guard:
//   • Prevents duplicate / concurrent OTP requests or verification submissions.
//   • Enforces OTP resend cooldown, max request/verify caps, and expiry checks.
//   • Pins the device's upstream proxy across interactive OTP/verification so
//     ProxyAutoRotationService never force-stops com.shopee.vn or flips IP mid-OTP.
//   • Preserves raw provider error codes (F00, F01, F02, HTTP 429, CAPTCHA)
//     without fabricating unverified Shopee server causes, and halts automation.
//   • Masks account identifiers and NEVER logs or stores raw OTPs, cookies,
//     access tokens, or passwords.
// ===========================================================================
using System.Collections.Concurrent;
using System.Security.Cryptography;
using BoxPhone.Networking.KillSwitch;

namespace BoxPhone.Application.Auth;

public sealed record ShopeeAuthActionResult(
    bool                       Success,
    int                        StatusCode,
    string?                    ErrorCode,
    string                     Message,
    ShopeeAuthSessionSnapshot? Snapshot);

public sealed record PostLoginGateResult(
    bool                   Ready,
    ShopeeAuthSessionState AuthState,
    string?                CorrelationId,
    string                 Reason);

public sealed class ShopeeAuthSessionManager : IDisposable
{
    public const int DefaultMaxOtpRequests          = 3;
    public const int DefaultMaxVerifyAttempts       = 5;
    public const int DefaultResendCooldownSeconds   = 60;
    public const int DefaultOtpTtlSeconds           = 180;
    public const int DefaultSessionTimeoutMinutes   = 15;

    private sealed class SessionEntry
    {
        public SemaphoreSlim           Gate { get; } = new(1, 1);
        public string                  CorrelationId { get; set; } = string.Empty;
        public ShopeeAuthSessionState  State { get; set; } = ShopeeAuthSessionState.Idle;
        public DateTimeOffset          UpdatedUtc { get; set; }
        public DateTimeOffset?         OtpRequestedUtc { get; set; }
        public DateTimeOffset?         OtpResendAvailableUtc { get; set; }
        public DateTimeOffset?         OtpExpiresUtc { get; set; }
        public int                     OtpRequestCount { get; set; }
        public int                     VerifyAttemptCount { get; set; }
        public string                  MaskedAccountHint { get; set; } = string.Empty;
        public string                  Market { get; set; } = "VN";
        public bool                    AutomationBlocked { get; set; }
        public string?                 LastErrorCode { get; set; }
        public ShopeeErrorSource?      LastErrorSource { get; set; }
        public string?                 LastMessage { get; set; }
        public ShopeeAuthErrorInfo?    LastError { get; set; }
        public IDisposable?            ProxyPinLease { get; set; }
    }

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly DeviceActorSupervisor?                     _supervisor;
    private readonly HardKillSwitch?                            _killSwitch;
    private readonly IUpstreamProxyFactory?                     _proxyFactory;
    private readonly ITelemetryPublisher?                       _telemetry;
    private readonly ILogger<ShopeeAuthSessionManager>          _log;
    private readonly Func<DateTimeOffset>                       _utcNow;
    private readonly TimeSpan                                   _sessionTimeout;

    public ShopeeAuthSessionManager(
        ILogger<ShopeeAuthSessionManager> log,
        DeviceActorSupervisor?            supervisor     = null,
        HardKillSwitch?                   killSwitch     = null,
        IUpstreamProxyFactory?            proxyFactory   = null,
        ITelemetryPublisher?              telemetry      = null,
        Func<DateTimeOffset>?             utcNow         = null,
        TimeSpan?                         sessionTimeout = null)
    {
        _log            = log;
        _supervisor     = supervisor;
        _killSwitch     = killSwitch;
        _proxyFactory   = proxyFactory;
        _telemetry      = telemetry;
        _utcNow         = utcNow ?? (() => DateTimeOffset.UtcNow);
        _sessionTimeout = sessionTimeout ?? TimeSpan.FromMinutes(DefaultSessionTimeoutMinutes);
    }

    public ShopeeAuthSessionSnapshot GetSnapshot(string serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            throw new ArgumentException("Invalid device serial.", nameof(serial));

        if (!_sessions.TryGetValue(serial.Trim(), out var entry))
            return CreateIdleSnapshot(serial.Trim());

        lock (entry)
        {
            ExpireStaleSessionIfNeeded(serial.Trim(), entry);
            return ToSnapshot(serial.Trim(), entry);
        }
    }

    public IReadOnlyList<ShopeeAuthSessionSnapshot> GetAllSnapshots()
    {
        var list = new List<ShopeeAuthSessionSnapshot>(_sessions.Count);
        foreach (var kv in _sessions)
        {
            lock (kv.Value)
            {
                ExpireStaleSessionIfNeeded(kv.Key, kv.Value);
                list.Add(ToSnapshot(kv.Key, kv.Value));
            }
        }
        return list.OrderBy(x => x.DeviceSerial, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// True while a device is actively going through login / OTP entry / manual verification
    /// so background proxy rotation defers IP switches and never force-stops Shopee mid-OTP.
    /// </summary>
    public bool IsAuthSessionActive(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || !_sessions.TryGetValue(serial.Trim(), out var entry))
            return false;

        lock (entry)
        {
            ExpireStaleSessionIfNeeded(serial.Trim(), entry);
            return entry.State is ShopeeAuthSessionState.AuthenticationPending
                or ShopeeAuthSessionState.OtpRequesting
                or ShopeeAuthSessionState.OtpSent
                or ShopeeAuthSessionState.OtpVerifying
                or ShopeeAuthSessionState.VerificationRequired
                or ShopeeAuthSessionState.OtpExpired;
        }
    }

    /// <summary>
    /// True when automation workflows must NOT start because interactive login/OTP is active
    /// or a provider/security error (F00/F01/429/CAPTCHA/Restricted) requires manual intervention.
    /// </summary>
    public bool IsAutomationBlocked(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || !_sessions.TryGetValue(serial.Trim(), out var entry))
            return false;

        lock (entry)
        {
            ExpireStaleSessionIfNeeded(serial.Trim(), entry);
            return entry.AutomationBlocked || IsBlockingState(entry.State);
        }
    }

    /// <summary>
    /// Explicit post-login authorization gate checked before privileged account actions execute.
    /// </summary>
    public PostLoginGateResult CheckPostLoginReady(string serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return new PostLoginGateResult(false, ShopeeAuthSessionState.Failed, null, "Serial thiết bị không hợp lệ.");

        string clean = serial.Trim();
        if (_killSwitch is not null && _killSwitch.IsDeviceRegistered(clean) && _killSwitch.GetState(clean) == KillSwitchState.Active)
            return new PostLoginGateResult(false, ShopeeAuthSessionState.Failed, null, "Kill-Switch mạng đang khóa.");

        if (_supervisor is not null && _supervisor.TryGet(clean, out var actor) && actor is DeviceActor da && da.IsCircuitBreakerOpen)
            return new PostLoginGateResult(false, ShopeeAuthSessionState.VerificationRequired, null, "Circuit breaker thiết bị đang mở (CAPTCHA/Fxx).");

        if (!_sessions.TryGetValue(clean, out var entry))
            return new PostLoginGateResult(false, ShopeeAuthSessionState.Idle, null, "Thiết bị chưa hoàn tất xác nhận đăng nhập.");

        lock (entry)
        {
            ExpireStaleSessionIfNeeded(clean, entry);
            if (entry.State == ShopeeAuthSessionState.Authenticated && !entry.AutomationBlocked)
                return new PostLoginGateResult(true, entry.State, entry.CorrelationId, "Phiên đăng nhập hợp lệ.");

            return new PostLoginGateResult(false, entry.State, entry.CorrelationId,
                $"Trạng thái phiên hiện tại là {entry.State} (chưa Authenticated).");
        }
    }

    public async Task<ShopeeAuthActionResult> StartSessionAsync(
        string            serial,
        string?           accountHint,
        string?           market        = "VN",
        string?           correlationId = null,
        CancellationToken ct            = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị (serial) không hợp lệ.");

        string cleanSerial = serial.Trim();

        if (!ShopeeAuthInputValidator.TryValidateMarket(market, out string normalizedMarket))
            return FailResult(400, "INVALID_MARKET", $"Thị trường '{market}' không được hỗ trợ.");

        if (!ShopeeAuthInputValidator.TryValidateAndMaskAccountHint(accountHint, normalizedMarket, out string maskedHint, out string? accountErr))
            return FailResult(400, "INVALID_ACCOUNT_INPUT", accountErr!);

        if (_killSwitch is not null && _killSwitch.IsDeviceRegistered(cleanSerial) && _killSwitch.GetState(cleanSerial) == KillSwitchState.Active)
            return FailResult(409, "KILL_SWITCH_ACTIVE", "Mạng thiết bị đang bị khóa (HardKillSwitch Active) — hãy kết nối proxy sạch trước khi đăng nhập.");

        if (_supervisor is not null && _supervisor.TryGet(cleanSerial, out var rawActor) && rawActor is DeviceActor da && da.IsCircuitBreakerOpen)
            return FailResult(409, "CIRCUIT_BREAKER_OPEN", "Thiết bị đang mở Circuit Breaker (F00/F01/CAPTCHA) — hãy kiểm tra & Reset thủ công trước.");

        var entry = GetOrAddEntry(cleanSerial);
        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        try
        {
            lock (entry)
            {
                ExpireStaleSessionIfNeeded(cleanSerial, entry);

                if (entry.State is ShopeeAuthSessionState.AuthenticationPending
                    or ShopeeAuthSessionState.OtpRequesting
                    or ShopeeAuthSessionState.OtpSent
                    or ShopeeAuthSessionState.OtpVerifying
                    or ShopeeAuthSessionState.VerificationRequired)
                {
                    return new ShopeeAuthActionResult(
                        false,
                        409,
                        "AUTH_SESSION_ALREADY_IN_PROGRESS",
                        $"Phiên đăng nhập đang chạy ở trạng thái {entry.State} (CorrelationId={entry.CorrelationId}). Hãy hủy hoặc đặt lại trước khi tạo phiên mới.",
                        ToSnapshot(cleanSerial, entry));
                }

                if (entry.State is ShopeeAuthSessionState.RateLimited or ShopeeAuthSessionState.AccountRestricted)
                {
                    return new ShopeeAuthActionResult(
                        false,
                        409,
                        entry.LastErrorCode ?? entry.State.ToString().ToUpperInvariant(),
                        $"Thiết bị đang bị chặn ({entry.State}). Cần Reset phiên auth thủ công sau khi hết thời gian chờ.",
                        ToSnapshot(cleanSerial, entry));
                }

                string corrId = string.IsNullOrWhiteSpace(correlationId)
                    ? GenerateCorrelationId()
                    : correlationId.Trim();

                EnsureProxyPinnedLocked(cleanSerial, entry);

                entry.CorrelationId        = corrId;
                entry.State                = ShopeeAuthSessionState.AuthenticationPending;
                entry.UpdatedUtc           = _utcNow();
                entry.OtpRequestedUtc      = null;
                entry.OtpResendAvailableUtc= null;
                entry.OtpExpiresUtc        = null;
                entry.OtpRequestCount      = 0;
                entry.VerifyAttemptCount   = 0;
                entry.MaskedAccountHint    = maskedHint;
                entry.Market               = normalizedMarket;
                entry.AutomationBlocked    = true;
                entry.LastErrorCode        = null;
                entry.LastErrorSource      = null;
                entry.LastError            = null;
                entry.LastMessage          = $"Khởi tạo phiên đăng nhập ({normalizedMarket}) cho {maskedHint}. Proxy đã được giữ IP cố định.";

                snap = ToSnapshot(cleanSerial, entry);
            }

            _log.LogInformation("[Auth:{Serial}:{Corr}] Session started for {Hint} ({Market}).",
                cleanSerial, snap.CorrelationId, snap.MaskedAccountHint, snap.Market);
            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, null, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<ShopeeAuthActionResult> BeginOtpRequestAsync(
        string            serial,
        string?           correlationId = null,
        CancellationToken ct            = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị không hợp lệ.");

        string cleanSerial = serial.Trim();
        if (!_sessions.TryGetValue(cleanSerial, out var entry))
            return FailResult(409, "AUTH_SESSION_NOT_STARTED", "Chưa khởi tạo phiên đăng nhập.");

        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        try
        {
            var now = _utcNow();
            lock (entry)
            {
                ExpireStaleSessionIfNeeded(cleanSerial, entry);
                if (!MatchesCorrelation(entry, correlationId))
                    return ConflictCorrelation(cleanSerial, entry, correlationId);

                if (entry.State == ShopeeAuthSessionState.OtpRequesting)
                {
                    return new ShopeeAuthActionResult(false, 409, "DUPLICATE_OTP_REQUEST",
                        "Yêu cầu gửi OTP trước đó vẫn đang xử lý — chặn gửi trùng.", ToSnapshot(cleanSerial, entry));
                }

                if (entry.State is not (ShopeeAuthSessionState.AuthenticationPending
                    or ShopeeAuthSessionState.OtpSent
                    or ShopeeAuthSessionState.OtpExpired))
                {
                    return new ShopeeAuthActionResult(false, 409, "INVALID_STATE_TRANSITION",
                        $"Không thể yêu cầu OTP từ trạng thái {entry.State}.", ToSnapshot(cleanSerial, entry));
                }

                if (entry.OtpRequestCount >= DefaultMaxOtpRequests)
                {
                    return new ShopeeAuthActionResult(false, 429, "OTP_REQUEST_LIMIT_EXCEEDED",
                        $"Đã đạt giới hạn {DefaultMaxOtpRequests} lần gửi OTP trong phiên này.", ToSnapshot(cleanSerial, entry));
                }

                if (entry.OtpResendAvailableUtc is DateTimeOffset resendAt && now < resendAt)
                {
                    int waitSec = Math.Max(1, (int)Math.Ceiling((resendAt - now).TotalSeconds));
                    return new ShopeeAuthActionResult(false, 429, "OTP_RESEND_COOLDOWN",
                        $"Vui lòng đợi thêm {waitSec}s trước khi gửi lại OTP.", ToSnapshot(cleanSerial, entry));
                }

                EnsureProxyPinnedLocked(cleanSerial, entry);
                entry.State             = ShopeeAuthSessionState.OtpRequesting;
                entry.OtpRequestCount  += 1;
                entry.OtpRequestedUtc   = now;
                entry.UpdatedUtc        = now;
                entry.AutomationBlocked = true;
                entry.LastErrorCode     = null;
                entry.LastErrorSource   = null;
                entry.LastError         = null;
                entry.LastMessage       = $"Đang gửi yêu cầu OTP lần #{entry.OtpRequestCount}/{DefaultMaxOtpRequests}.";
                snap = ToSnapshot(cleanSerial, entry);
            }

            _log.LogInformation("[Auth:{Serial}:{Corr}] OtpRequesting #{Count}.",
                cleanSerial, snap.CorrelationId, snap.OtpRequestCount);
            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, null, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<ShopeeAuthActionResult> MarkOtpSentAsync(
        string            serial,
        int?              otpTtlSeconds         = null,
        int?              resendCooldownSeconds = null,
        string?           correlationId         = null,
        CancellationToken ct                    = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị không hợp lệ.");

        string cleanSerial = serial.Trim();
        if (!_sessions.TryGetValue(cleanSerial, out var entry))
            return FailResult(409, "AUTH_SESSION_NOT_STARTED", "Chưa khởi tạo phiên đăng nhập.");

        int ttlSec      = Math.Clamp(otpTtlSeconds ?? DefaultOtpTtlSeconds, 30, 600);
        int cooldownSec = Math.Clamp(resendCooldownSeconds ?? DefaultResendCooldownSeconds, 15, 300);

        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        try
        {
            var now = _utcNow();
            lock (entry)
            {
                ExpireStaleSessionIfNeeded(cleanSerial, entry);
                if (!MatchesCorrelation(entry, correlationId))
                    return ConflictCorrelation(cleanSerial, entry, correlationId);

                if (entry.State is not (ShopeeAuthSessionState.OtpRequesting or ShopeeAuthSessionState.AuthenticationPending))
                {
                    return new ShopeeAuthActionResult(false, 409, "INVALID_STATE_TRANSITION",
                        $"Không thể chuyển sang OtpSent từ trạng thái {entry.State}.", ToSnapshot(cleanSerial, entry));
                }

                EnsureProxyPinnedLocked(cleanSerial, entry);
                entry.State                 = ShopeeAuthSessionState.OtpSent;
                entry.UpdatedUtc            = now;
                entry.OtpRequestedUtc     ??= now;
                entry.OtpResendAvailableUtc = now.AddSeconds(cooldownSec);
                entry.OtpExpiresUtc         = now.AddSeconds(ttlSec);
                entry.VerifyAttemptCount    = 0; // reset verify attempt quota for newly issued OTP
                entry.AutomationBlocked     = true;
                entry.LastMessage           = $"Đã gửi OTP (hết hạn sau {ttlSec}s, gửi lại sau {cooldownSec}s). Đang chờ nhập mã.";
                snap = ToSnapshot(cleanSerial, entry);
            }

            _log.LogInformation("[Auth:{Serial}:{Corr}] OtpSent (TTL={Ttl}s, Cooldown={Cd}s).",
                cleanSerial, snap.CorrelationId, ttlSec, cooldownSec);
            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, null, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<ShopeeAuthActionResult> BeginOtpVerificationAsync(
        string            serial,
        int?              otpLength     = null,
        string?           correlationId = null,
        CancellationToken ct            = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị không hợp lệ.");

        if (!ShopeeAuthInputValidator.IsValidOtpShape(otpLength))
            return FailResult(400, "INVALID_OTP_LENGTH", "Độ dài mã OTP phải từ 4 đến 8 chữ số.");

        string cleanSerial = serial.Trim();
        if (!_sessions.TryGetValue(cleanSerial, out var entry))
            return FailResult(409, "AUTH_SESSION_NOT_STARTED", "Chưa có phiên OTP đang hoạt động.");

        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        bool expiredTransition = false;
        try
        {
            var now = _utcNow();
            lock (entry)
            {
                ExpireStaleSessionIfNeeded(cleanSerial, entry);
                if (!MatchesCorrelation(entry, correlationId))
                    return ConflictCorrelation(cleanSerial, entry, correlationId);

                if (entry.State == ShopeeAuthSessionState.OtpVerifying)
                {
                    return new ShopeeAuthActionResult(false, 409, "DUPLICATE_OTP_VERIFY",
                        "Yêu cầu xác minh OTP trước đó vẫn đang chờ kết quả — chặn gửi trùng.", ToSnapshot(cleanSerial, entry));
                }

                if (entry.State == ShopeeAuthSessionState.OtpExpired)
                {
                    return new ShopeeAuthActionResult(false, 409, "OTP_EXPIRED",
                        entry.LastMessage ?? "Mã OTP đã hết hạn — không gửi xác minh mã cũ.", ToSnapshot(cleanSerial, entry));
                }

                if (entry.State != ShopeeAuthSessionState.OtpSent)
                {
                    return new ShopeeAuthActionResult(false, 409, "INVALID_STATE_TRANSITION",
                        $"Không thể xác minh OTP khi trạng thái là {entry.State}.", ToSnapshot(cleanSerial, entry));
                }

                if (entry.OtpExpiresUtc is DateTimeOffset exp && now >= exp)
                {
                    entry.State           = ShopeeAuthSessionState.OtpExpired;
                    entry.UpdatedUtc      = now;
                    entry.LastErrorCode   = "OTP_EXPIRED";
                    entry.LastErrorSource = ShopeeErrorSource.SessionState;
                    entry.LastError       = ShopeeAuthErrorClassifier.Classify("OTP_EXPIRED");
                    entry.LastMessage     = "Mã OTP đã hết hạn — không gửi xác minh mã cũ.";
                    snap = ToSnapshot(cleanSerial, entry);
                    expiredTransition = true;
                }
                else if (entry.VerifyAttemptCount >= DefaultMaxVerifyAttempts)
                {
                    return new ShopeeAuthActionResult(false, 429, "OTP_VERIFY_LIMIT_EXCEEDED",
                        $"Đã vượt quá {DefaultMaxVerifyAttempts} lần thử xác minh OTP.", ToSnapshot(cleanSerial, entry));
                }
                else
                {
                    EnsureProxyPinnedLocked(cleanSerial, entry);
                    entry.State               = ShopeeAuthSessionState.OtpVerifying;
                    entry.VerifyAttemptCount += 1;
                    entry.UpdatedUtc          = now;
                    entry.AutomationBlocked   = true;
                    entry.LastMessage         = $"Đang xác minh OTP lần #{entry.VerifyAttemptCount}/{DefaultMaxVerifyAttempts} — chưa đánh dấu đăng nhập thành công.";
                    snap = ToSnapshot(cleanSerial, entry);
                }
            }

            if (expiredTransition)
            {
                _log.LogWarning("[Auth:{Serial}:{Corr}] OTP expired before verification.", cleanSerial, snap.CorrelationId);
                await PublishSnapshotAsync(snap, ct);
                return new ShopeeAuthActionResult(false, 409, "OTP_EXPIRED", snap.LastMessage!, snap);
            }

            _log.LogInformation("[Auth:{Serial}:{Corr}] OtpVerifying attempt #{Count}.",
                cleanSerial, snap.CorrelationId, snap.VerifyAttemptCount);
            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, null, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<ShopeeAuthActionResult> CompleteAuthenticationAsync(
        string            serial,
        string?           correlationId = null,
        CancellationToken ct            = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị không hợp lệ.");

        string cleanSerial = serial.Trim();
        if (!_sessions.TryGetValue(cleanSerial, out var entry))
            return FailResult(409, "AUTH_SESSION_NOT_STARTED", "Không tìm thấy phiên đăng nhập.");

        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        try
        {
            var now = _utcNow();
            lock (entry)
            {
                ExpireStaleSessionIfNeeded(cleanSerial, entry);
                if (!MatchesCorrelation(entry, correlationId))
                    return ConflictCorrelation(cleanSerial, entry, correlationId);

                if (entry.State is not (ShopeeAuthSessionState.OtpVerifying
                    or ShopeeAuthSessionState.VerificationRequired
                    or ShopeeAuthSessionState.AuthenticationPending))
                {
                    return new ShopeeAuthActionResult(false, 409, "INVALID_STATE_TRANSITION",
                        $"Không thể đánh dấu Authenticated từ trạng thái {entry.State}.", ToSnapshot(cleanSerial, entry));
                }

                entry.State              = ShopeeAuthSessionState.Authenticated;
                entry.UpdatedUtc         = now;
                entry.AutomationBlocked  = false;
                entry.LastErrorCode      = null;
                entry.LastErrorSource    = ShopeeErrorSource.None;
                entry.LastError          = null;
                entry.LastMessage        = "Xác thực đăng nhập Shopee đã được xác nhận hợp lệ.";
                ReleaseProxyPinLocked(entry);
                snap = ToSnapshot(cleanSerial, entry);
            }

            _log.LogInformation("[Auth:{Serial}:{Corr}] Authentication completed cleanly.", cleanSerial, snap.CorrelationId);
            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, null, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<ShopeeAuthActionResult> RecordProviderOutcomeAsync(
        string            serial,
        string?           rawCode,
        int?              httpStatusCode    = null,
        string?           message           = null,
        int?              retryAfterSeconds = null,
        string?           correlationId     = null,
        CancellationToken ct                = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị không hợp lệ.");

        string cleanSerial = serial.Trim();
        var retryAfter = retryAfterSeconds is > 0 ? TimeSpan.FromSeconds(retryAfterSeconds.Value) : (TimeSpan?)null;
        var errorInfo = ShopeeAuthErrorClassifier.Classify(rawCode, httpStatusCode, message, retryAfter);

        var entry = GetOrAddEntry(cleanSerial);
        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        bool shouldTripActor = false;

        try
        {
            var now = _utcNow();
            lock (entry)
            {
                if (!string.IsNullOrWhiteSpace(correlationId) &&
                    !string.IsNullOrWhiteSpace(entry.CorrelationId) &&
                    !MatchesCorrelation(entry, correlationId))
                {
                    return ConflictCorrelation(cleanSerial, entry, correlationId);
                }

                if (string.IsNullOrWhiteSpace(entry.CorrelationId))
                    entry.CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? GenerateCorrelationId() : correlationId.Trim();

                ShopeeAuthSessionState nextState = errorInfo.Classification switch
                {
                    "VERIFICATION_OR_CAPTCHA_REQUIRED"   => ShopeeAuthSessionState.VerificationRequired,
                    "RATE_LIMITED_429"                   => ShopeeAuthSessionState.RateLimited,
                    "ACCOUNT_RESTRICTED_OR_BLOCKED"      => ShopeeAuthSessionState.AccountRestricted,
                    "OTP_EXPIRED"                        => ShopeeAuthSessionState.OtpExpired,
                    "OTP_INVALID_OR_USED"                => entry.State == ShopeeAuthSessionState.OtpVerifying
                                                             ? ShopeeAuthSessionState.OtpSent
                                                             : ShopeeAuthSessionState.Failed,
                    "SESSION_EXPIRED_OR_UNAUTHORIZED_401" => ShopeeAuthSessionState.SessionExpired,
                    _                                    => ShopeeAuthSessionState.Failed
                };

                entry.State             = nextState;
                entry.UpdatedUtc        = now;
                entry.AutomationBlocked = errorInfo.BlocksAutomation || IsBlockingState(nextState);
                entry.LastErrorCode     = errorInfo.RawCode;
                entry.LastErrorSource   = errorInfo.Source;
                entry.LastError         = errorInfo;
                entry.LastMessage       = string.IsNullOrWhiteSpace(message)
                    ? errorInfo.OperatorGuidance
                    : $"{errorInfo.RawCode}: {message}";

                if (errorInfo.PreservesProxyIp && nextState is ShopeeAuthSessionState.VerificationRequired or ShopeeAuthSessionState.OtpSent)
                    EnsureProxyPinnedLocked(cleanSerial, entry);
                else if (!IsBlockingState(nextState))
                    ReleaseProxyPinLocked(entry);

                shouldTripActor = errorInfo.BlocksAutomation;
                snap = ToSnapshot(cleanSerial, entry);
            }

            _log.LogWarning(
                "[Auth:{Serial}:{Corr}] Error recorded Code={Code}, Http={Http}, Source={Source}, State={State}, Classification={Class}.",
                cleanSerial, snap.CorrelationId, errorInfo.RawCode, errorInfo.HttpStatusCode,
                errorInfo.Source, snap.State, errorInfo.Classification);

            if (shouldTripActor && _supervisor is not null)
            {
                await _supervisor.SendAsync(cleanSerial, new ActorMessage.StopWorkflow(), ct);
                if (_supervisor.TryGet(cleanSerial, out var actor) && actor is DeviceActor da && !da.IsCircuitBreakerOpen)
                    da.TripCircuitBreaker($"Auth session halt [{errorInfo.RawCode}]: {errorInfo.Classification}");
            }

            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, errorInfo.RawCode, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<ShopeeAuthActionResult> CancelOrResetAsync(
        string            serial,
        bool              resetToIdle = false,
        string?           reason      = null,
        CancellationToken ct          = default)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return FailResult(400, "INVALID_SERIAL", "Mã thiết bị không hợp lệ.");

        string cleanSerial = serial.Trim();
        if (!_sessions.TryGetValue(cleanSerial, out var entry))
        {
            var idle = CreateIdleSnapshot(cleanSerial);
            return new ShopeeAuthActionResult(true, 200, null, "Phiên đã ở trạng thái Idle.", idle);
        }

        await entry.Gate.WaitAsync(ct);
        ShopeeAuthSessionSnapshot snap;
        try
        {
            lock (entry)
            {
                ReleaseProxyPinLocked(entry);
                entry.State                 = resetToIdle ? ShopeeAuthSessionState.Idle : ShopeeAuthSessionState.Cancelled;
                entry.UpdatedUtc            = _utcNow();
                entry.OtpRequestedUtc       = null;
                entry.OtpResendAvailableUtc = null;
                entry.OtpExpiresUtc         = null;
                entry.AutomationBlocked     = false;
                entry.LastMessage           = string.IsNullOrWhiteSpace(reason)
                    ? (resetToIdle ? "Đã đặt lại trạng thái phiên đăng nhập về Idle." : "Người vận hành đã hủy phiên đăng nhập OTP.")
                    : reason.Trim();
                if (resetToIdle)
                {
                    entry.CorrelationId      = string.Empty;
                    entry.OtpRequestCount    = 0;
                    entry.VerifyAttemptCount = 0;
                    entry.MaskedAccountHint  = string.Empty;
                    entry.LastErrorCode      = null;
                    entry.LastErrorSource    = null;
                    entry.LastError          = null;
                }
                snap = ToSnapshot(cleanSerial, entry);
            }

            _log.LogInformation("[Auth:{Serial}:{Corr}] Session {Action}.",
                cleanSerial, snap.CorrelationId, resetToIdle ? "reset to Idle" : "cancelled");
            await PublishSnapshotAsync(snap, ct);
            return new ShopeeAuthActionResult(true, 200, null, snap.LastMessage!, snap);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>Clears any transient OTP state and proxy pin when a 6-step device reset runs.</summary>
    public Task NotifyDeviceSessionResetAsync(string serial, CancellationToken ct = default)
        => CancelOrResetAsync(serial, resetToIdle: true, reason: "6-Step Device Session Reset cleared prior auth session.", ct);

    /// <summary>Synchronizes Vision AI F00/F01/Captcha detections into the device auth state.</summary>
    public Task TryRecordVisionDetectionAsync(string serial, string rawCode, string detail, CancellationToken ct = default)
    {
        string norm = (rawCode ?? string.Empty).Trim().ToUpperInvariant();
        bool isCriticalProviderSignal = norm is "F00" or "SHOPEE_ERROR_F00"
            or "F01" or "SHOPEE_ERROR_F01"
            or "F02" or "SHOPEE_ERROR_F02"
            or "D01" or "SHOPEE_ERROR_D01"
            or "M01" or "SHOPEE_ERROR_M01"
            or "M02" or "SHOPEE_ERROR_M02"
            or "CAPTCHA" or "CAPTCHA_REQUIRED" or "VERIFICATION_REQUIRED"
            or "ACCOUNT_RESTRICTED" or "LOGIN_BLOCKED";

        if (!IsAuthSessionActive(serial) && !isCriticalProviderSignal)
            return Task.CompletedTask;

        return RecordProviderOutcomeAsync(serial, rawCode, httpStatusCode: null, message: detail, ct: ct);
    }

    private SessionEntry GetOrAddEntry(string serial)
        => _sessions.GetOrAdd(serial, _ => new SessionEntry { UpdatedUtc = _utcNow() });

    private void EnsureProxyPinnedLocked(string serial, SessionEntry entry)
    {
        if (entry.ProxyPinLease is not null || _proxyFactory is null) return;
        try
        {
            entry.ProxyPinLease = _proxyFactory.Create(serial)?.PinForCriticalWorkflow();
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[Auth:{Serial}] Could not acquire proxy pin lease.", serial);
        }
    }

    private static void ReleaseProxyPinLocked(SessionEntry entry)
    {
        var lease = entry.ProxyPinLease;
        entry.ProxyPinLease = null;
        try { lease?.Dispose(); } catch { }
    }

    private void ExpireStaleSessionIfNeeded(string serial, SessionEntry entry)
    {
        var now = _utcNow();
        if (entry.State == ShopeeAuthSessionState.OtpSent &&
            entry.OtpExpiresUtc is DateTimeOffset otpExp &&
            now >= otpExp)
        {
            entry.State           = ShopeeAuthSessionState.OtpExpired;
            entry.UpdatedUtc      = now;
            entry.LastErrorCode   = "OTP_EXPIRED";
            entry.LastErrorSource = ShopeeErrorSource.SessionState;
            entry.LastError       = ShopeeAuthErrorClassifier.Classify("OTP_EXPIRED");
            entry.LastMessage     = "Mã OTP đã hết hạn theo thời lượng phiên.";
        }

        bool isActive = entry.State is ShopeeAuthSessionState.AuthenticationPending
            or ShopeeAuthSessionState.OtpRequesting
            or ShopeeAuthSessionState.OtpSent
            or ShopeeAuthSessionState.OtpVerifying
            or ShopeeAuthSessionState.VerificationRequired
            or ShopeeAuthSessionState.OtpExpired;

        if (isActive && now - entry.UpdatedUtc >= _sessionTimeout)
        {
            _log.LogWarning("[Auth:{Serial}:{Corr}] Auth session expired due to inactivity ({Min}m).",
                serial, entry.CorrelationId, _sessionTimeout.TotalMinutes);
            entry.State             = ShopeeAuthSessionState.SessionExpired;
            entry.UpdatedUtc        = now;
            entry.AutomationBlocked = true;
            entry.LastErrorCode     = "SESSION_EXPIRED";
            entry.LastErrorSource   = ShopeeErrorSource.SessionState;
            entry.LastError         = ShopeeAuthErrorClassifier.Classify("SESSION_EXPIRED");
            entry.LastMessage       = "Phiên xác thực đã hết hạn do quá thời gian chờ.";
            ReleaseProxyPinLocked(entry);
        }
    }

    private static bool IsBlockingState(ShopeeAuthSessionState state)
        => state is ShopeeAuthSessionState.AuthenticationPending
            or ShopeeAuthSessionState.OtpRequesting
            or ShopeeAuthSessionState.OtpSent
            or ShopeeAuthSessionState.OtpVerifying
            or ShopeeAuthSessionState.VerificationRequired
            or ShopeeAuthSessionState.RateLimited
            or ShopeeAuthSessionState.AccountRestricted
            or ShopeeAuthSessionState.SessionExpired;

    private static bool MatchesCorrelation(SessionEntry entry, string? correlationId)
        => string.IsNullOrWhiteSpace(correlationId)
        || string.Equals(entry.CorrelationId, correlationId.Trim(), StringComparison.OrdinalIgnoreCase);

    private static ShopeeAuthActionResult ConflictCorrelation(string serial, SessionEntry entry, string? supplied)
        => new(false, 409, "CORRELATION_MISMATCH",
            $"CorrelationId '{supplied}' không khớp phiên hiện tại '{entry.CorrelationId}'.",
            ToSnapshot(serial, entry));

    private static ShopeeAuthActionResult FailResult(int code, string errCode, string msg)
        => new(false, code, errCode, msg, null);

    private static string GenerateCorrelationId()
        => "auth-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    private ShopeeAuthSessionSnapshot CreateIdleSnapshot(string serial)
        => new(
            DeviceSerial: serial,
            CorrelationId: string.Empty,
            State: ShopeeAuthSessionState.Idle,
            UpdatedUtc: _utcNow(),
            OtpRequestedUtc: null,
            OtpResendAvailableUtc: null,
            OtpExpiresUtc: null,
            OtpRequestCount: 0,
            VerifyAttemptCount: 0,
            MaxOtpRequests: DefaultMaxOtpRequests,
            MaxVerifyAttempts: DefaultMaxVerifyAttempts,
            MaskedAccountHint: string.Empty,
            Market: "VN",
            AutomationBlocked: false,
            ProxyPinned: false,
            LastErrorCode: null,
            LastErrorSource: null,
            LastMessage: null,
            LastError: null);

    private static ShopeeAuthSessionSnapshot ToSnapshot(string serial, SessionEntry e)
        => new(
            DeviceSerial: serial,
            CorrelationId: e.CorrelationId,
            State: e.State,
            UpdatedUtc: e.UpdatedUtc,
            OtpRequestedUtc: e.OtpRequestedUtc,
            OtpResendAvailableUtc: e.OtpResendAvailableUtc,
            OtpExpiresUtc: e.OtpExpiresUtc,
            OtpRequestCount: e.OtpRequestCount,
            VerifyAttemptCount: e.VerifyAttemptCount,
            MaxOtpRequests: DefaultMaxOtpRequests,
            MaxVerifyAttempts: DefaultMaxVerifyAttempts,
            MaskedAccountHint: e.MaskedAccountHint,
            Market: e.Market,
            AutomationBlocked: e.AutomationBlocked,
            ProxyPinned: e.ProxyPinLease is not null,
            LastErrorCode: e.LastErrorCode,
            LastErrorSource: e.LastErrorSource,
            LastMessage: e.LastMessage,
            LastError: e.LastError);

    private async Task PublishSnapshotAsync(ShopeeAuthSessionSnapshot snap, CancellationToken ct)
    {
        if (_telemetry is null) return;
        try
        {
            await _telemetry.PublishAsync(TelemetryEvents.OnAuthSessionUpdated, snap, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "[Auth:{Serial}] Telemetry publish failed.", snap.DeviceSerial);
        }
    }

    public void Dispose()
    {
        foreach (var entry in _sessions.Values)
        {
            lock (entry) ReleaseProxyPinLocked(entry);
            entry.Gate.Dispose();
        }
        _sessions.Clear();
    }
}
