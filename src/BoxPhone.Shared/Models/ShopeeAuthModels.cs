// ===========================================================================
// BoxPhone.Shared.Models — Shopee OTP Authentication Lifecycle,
// Input Validation & Provider/Application Error Classification Models
// ===========================================================================
using System.Text.RegularExpressions;

namespace BoxPhone.Shared.Models;

/// <summary>Explicit authentication session lifecycle states per controlled device.</summary>
public enum ShopeeAuthSessionState
{
    Idle,
    AuthenticationPending,
    OtpRequesting,
    OtpSent,
    OtpVerifying,
    VerificationRequired,
    Authenticated,
    OtpExpired,
    SessionExpired,
    RateLimited,
    AccountRestricted,
    Failed,
    Cancelled
}

/// <summary>Root-cause classification distinguishing application bugs from Shopee server decisions.</summary>
public enum ShopeeErrorSource
{
    None,
    ClientInput,
    Frontend,
    Backend,
    SessionState,
    ConcurrencyRace,
    Network,
    UpstreamProxy,
    VisionDetector,
    ProviderDecision,
    Unknown
}

/// <summary>Structured error taxonomy entry that preserves raw provider codes without guessing.</summary>
public sealed record ShopeeAuthErrorInfo(
    string            RawCode,
    int?              HttpStatusCode,
    ShopeeErrorSource Source,
    bool              IsRetryable,
    bool              RequiresManualIntervention,
    bool              BlocksAutomation,
    bool              PreservesProxyIp,
    TimeSpan?         SuggestedCooldown,
    string            Classification,
    string            OperatorGuidance);

/// <summary>Live snapshot of a device's Shopee login / OTP session state (never stores OTP/token/cookie).</summary>
public sealed record ShopeeAuthSessionSnapshot(
    string                 DeviceSerial,
    string                 CorrelationId,
    ShopeeAuthSessionState State,
    DateTimeOffset         UpdatedUtc,
    DateTimeOffset?        OtpRequestedUtc,
    DateTimeOffset?        OtpResendAvailableUtc,
    DateTimeOffset?        OtpExpiresUtc,
    int                    OtpRequestCount,
    int                    VerifyAttemptCount,
    int                    MaxOtpRequests,
    int                    MaxVerifyAttempts,
    string                 MaskedAccountHint,
    string                 Market,
    bool                   AutomationBlocked,
    bool                   ProxyPinned,
    string?                LastErrorCode,
    ShopeeErrorSource?     LastErrorSource,
    string?                LastMessage,
    ShopeeAuthErrorInfo?   LastError);

/// <summary>Validates and redacts phone/username/market inputs for login diagnostics.</summary>
public static partial class ShopeeAuthInputValidator
{
    private static readonly HashSet<string> SupportedMarkets = new(StringComparer.OrdinalIgnoreCase)
    {
        "VN", "SG", "MY", "TH", "ID", "PH", "TW", "BR"
    };

    [GeneratedRegex(@"^(?:\+?84|0)(?:3|5|7|8|9)\d{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex VnPhoneRegex();

    [GeneratedRegex(@"^\d{4,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex GenerateOtpShapeRegex();

    public static bool TryValidateMarket(string? market, out string normalized)
    {
        string candidate = string.IsNullOrWhiteSpace(market) ? "VN" : market.Trim().ToUpperInvariant();
        if (!SupportedMarkets.Contains(candidate))
        {
            normalized = "VN";
            return false;
        }
        normalized = candidate;
        return true;
    }

    /// <summary>
    /// Validates a phone number (e.g. VN format 09xxxxxxxx / +849xxxxxxxx) or non-empty username/email,
    /// returning a masked diagnostic string so PII/secrets never enter logs.
    /// </summary>
    public static bool TryValidateAndMaskAccountHint(
        string? rawAccount,
        string market,
        out string maskedHint,
        out string? error)
    {
        maskedHint = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawAccount))
        {
            error = "Thiếu số điện thoại hoặc tên đăng nhập Shopee.";
            return false;
        }

        string trimmed = rawAccount.Trim();
        if (trimmed.Length > 64 || trimmed.Any(char.IsControl))
        {
            error = "Tài khoản vượt quá 64 ký tự hoặc chứa ký tự điều khiển.";
            return false;
        }

        string compactDigits = Regex.Replace(trimmed, @"[\s\-\(\)]", string.Empty);
        bool looksPhone = compactDigits.StartsWith('+') || compactDigits.All(char.IsDigit);

        if (looksPhone)
        {
            if (string.Equals(market, "VN", StringComparison.OrdinalIgnoreCase))
            {
                if (!VnPhoneRegex().IsMatch(compactDigits))
                {
                    error = "Số điện thoại Việt Nam không đúng định dạng (VD: 09xxxxxxxx hoặc +849xxxxxxxx).";
                    return false;
                }
            }
            else if (compactDigits.TrimStart('+').Length is < 8 or > 15 || !compactDigits.TrimStart('+').All(char.IsDigit))
            {
                error = $"Số điện thoại thị trường {market} không hợp lệ (8..15 chữ số).";
                return false;
            }
        }

        maskedHint = MaskIdentifier(compactDigits.Length >= 8 && looksPhone ? compactDigits : trimmed);
        return true;
    }

    public static bool IsValidOtpShape(int? otpLength)
        => otpLength is null or (>= 4 and <= 8);

    public static bool LooksLikeOtpCode(string? text)
        => !string.IsNullOrWhiteSpace(text) && GenerateOtpShapeRegex().IsMatch(text.Trim());

    public static string MaskIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string s = value.Trim();
        if (s.Length <= 3) return new string('*', s.Length);
        if (s.Length <= 6) return $"{s[0]}{new string('*', s.Length - 2)}{s[^1]}";
        return $"{s[..3]}{new string('*', s.Length - 6)}{s[^3..]}";
    }
}

/// <summary>
/// Maps raw error codes, Vision detections, and HTTP status codes into structured diagnostics
/// while keeping unverified Shopee server-side triggers explicitly marked.
/// </summary>
public static class ShopeeAuthErrorClassifier
{
    public static ShopeeAuthErrorInfo Classify(
        string? rawCode,
        int?    httpStatusCode = null,
        string? message        = null,
        TimeSpan? retryAfter   = null)
    {
        string code = (rawCode ?? string.Empty).Trim();
        string norm = code.ToUpperInvariant();
        string msgLower = (message ?? string.Empty).ToLowerInvariant();

        // Preserve exact error code for F00 / F01 / F02 / D01 / M01 / M02 without fabricating Shopee internals
        if (norm is "F00" or "SHOPEE_ERROR_F00")
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "F00" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromMinutes(15),
                Classification: "PROVIDER_ERROR_F00_UNVERIFIED_TRIGGER",
                OperatorGuidance: "Shopee trả mã lỗi F00 (nguyên nhân nội bộ phía Shopee: UNVERIFIED). Dừng thao tác tự động ngay, KHÔNG tự gửi lại OTP; kiểm tra lại thiết bị/tài khoản thủ công.");
        }

        if (norm is "F01" or "SHOPEE_ERROR_F01")
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "F01" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromMinutes(15),
                Classification: "PROVIDER_ERROR_F01_UNVERIFIED_TRIGGER",
                OperatorGuidance: "Shopee trả mã lỗi F01 (nguyên nhân nội bộ phía Shopee: UNVERIFIED). Dừng tự động hóa ngay, KHÔNG tự thử lại OTP liên tục; kiểm tra thủ công trạng thái tài khoản và xác minh.");
        }

        if (norm is "F02" or "SHOPEE_ERROR_F02")
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "F02" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromMinutes(15),
                Classification: "PROVIDER_ERROR_F02_UNVERIFIED_TRIGGER",
                OperatorGuidance: "Mã F02 được ghi nhận (nguyên nhân phía Shopee: UNVERIFIED). Tạm dừng tác vụ và kiểm tra thủ công.");
        }

        if (norm is "D01" or "M01" or "M02" or "SHOPEE_ERROR_D01" or "SHOPEE_ERROR_M01" or "SHOPEE_ERROR_M02")
        {
            return new ShopeeAuthErrorInfo(
                RawCode: code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromMinutes(10),
                Classification: "PROVIDER_ERROR_CODE_UNVERIFIED_TRIGGER",
                OperatorGuidance: $"Phát hiện mã {code} trên màn hình. Tạm dừng thao tác tự động để người vận hành kiểm tra.");
        }

        if (norm.Contains("CAPTCHA", StringComparison.Ordinal) ||
            norm == "VERIFICATION_REQUIRED" ||
            msgLower.Contains("captcha", StringComparison.Ordinal) ||
            msgLower.Contains("verify", StringComparison.Ordinal) ||
            msgLower.Contains("verification", StringComparison.Ordinal))
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "CAPTCHA_REQUIRED" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: null,
                Classification: "VERIFICATION_OR_CAPTCHA_REQUIRED",
                OperatorGuidance: "Shopee yêu cầu xác minh bổ sung / CAPTCHA. Giữ nguyên IP hiện tại để người vận hành xử lý thủ công trên màn hình.");
        }

        if (norm is "ACCOUNT_RESTRICTED" or "LOGIN_BLOCKED" ||
            msgLower.Contains("restricted", StringComparison.Ordinal) ||
            msgLower.Contains("locked", StringComparison.Ordinal) ||
            msgLower.Contains("banned", StringComparison.Ordinal))
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "ACCOUNT_RESTRICTED" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromMinutes(30),
                Classification: "ACCOUNT_RESTRICTED_OR_BLOCKED",
                OperatorGuidance: "Tài khoản bị Shopee từ chối/hạn chế đăng nhập. Dừng toàn bộ thao tác ngay.");
        }

        if (httpStatusCode == 429 || norm is "429" or "HTTP_429" or "RATE_LIMITED" ||
            msgLower.Contains("rate limit", StringComparison.Ordinal) ||
            msgLower.Contains("too many", StringComparison.Ordinal))
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "HTTP_429" : code,
                HttpStatusCode: httpStatusCode ?? 429,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: retryAfter ?? TimeSpan.FromMinutes(5),
                Classification: "RATE_LIMITED_429",
                OperatorGuidance: $"Hệ thống bị giới hạn tần suất (429). Chờ hết thời gian hồi ({(retryAfter ?? TimeSpan.FromMinutes(5)).TotalSeconds:0}s), KHÔNG spam request.");
        }

        if (norm is "OTP_EXPIRED" || msgLower.Contains("otp expired", StringComparison.Ordinal) || msgLower.Contains("hết hạn", StringComparison.Ordinal))
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "OTP_EXPIRED" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.SessionState,
                IsRetryable: true,
                RequiresManualIntervention: true,
                BlocksAutomation: false,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromSeconds(60),
                Classification: "OTP_EXPIRED",
                OperatorGuidance: "Mã OTP đã hết hạn. Chỉ gửi lại khi hết thời gian chờ cho phép và được người dùng xác nhận.");
        }

        if (norm is "OTP_INVALID" || msgLower.Contains("otp invalid", StringComparison.Ordinal) || msgLower.Contains("sai mã", StringComparison.Ordinal))
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "OTP_INVALID" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ClientInput,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: false,
                PreservesProxyIp: true,
                SuggestedCooldown: null,
                Classification: "OTP_INVALID_OR_USED",
                OperatorGuidance: "Mã OTP không đúng hoặc đã sử dụng. Kiểm tra kỹ mã mới nhất, tránh nhập sai nhiều lần.");
        }

        if (httpStatusCode == 401 || norm is "401" or "HTTP_401" or "SESSION_EXPIRED" or "ACCESS_DENIED" ||
            httpStatusCode == 403 || norm is "403" or "HTTP_403")
        {
            bool is401 = httpStatusCode == 401 || norm.Contains("401", StringComparison.Ordinal) || norm == "SESSION_EXPIRED";
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? $"HTTP_{httpStatusCode ?? 403}" : code,
                HttpStatusCode: httpStatusCode,
                Source: is401 ? ShopeeErrorSource.SessionState : ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: null,
                Classification: is401 ? "SESSION_EXPIRED_OR_UNAUTHORIZED_401" : "ACCESS_DENIED_403",
                OperatorGuidance: is401
                    ? "Phiên xác thực đã hết hạn hoặc thiếu quyền (401). Cần bắt đầu phiên đăng nhập mới."
                    : "Bị từ chối truy cập (403). Không retry tự động; kiểm tra quyền và trạng thái phiên.");
        }

        if (httpStatusCode == 408 || norm is "408" or "HTTP_408" or "NETWORK_TIMEOUT" or "TIMEOUT" ||
            msgLower.Contains("timeout", StringComparison.Ordinal))
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "HTTP_408_TIMEOUT" : code,
                HttpStatusCode: httpStatusCode ?? 408,
                Source: ShopeeErrorSource.Network,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromSeconds(30),
                Classification: "NETWORK_TIMEOUT_OUTCOME_UNKNOWN",
                OperatorGuidance: "Request bị timeout nên CHƯA RÕ phía Shopee đã xử lý OTP/đăng nhập hay chưa. KHÔNG tự gửi lại; hãy quan sát màn hình trước khi thao tác tiếp.");
        }

        if (httpStatusCode is >= 500 and < 600 || norm.StartsWith("5", StringComparison.Ordinal) && norm.Length == 3)
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? $"HTTP_{httpStatusCode}" : code,
                HttpStatusCode: httpStatusCode,
                Source: ShopeeErrorSource.ProviderDecision,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: true,
                PreservesProxyIp: true,
                SuggestedCooldown: TimeSpan.FromMinutes(2),
                Classification: "UPSTREAM_5XX_ERROR",
                OperatorGuidance: "Lỗi máy chủ phía đối tác/dịch vụ (5xx). Không spam retry; kiểm tra lại sau khi dịch vụ ổn định.");
        }

        if (httpStatusCode == 400 || norm is "400" or "HTTP_400")
        {
            return new ShopeeAuthErrorInfo(
                RawCode: string.IsNullOrWhiteSpace(code) ? "HTTP_400" : code,
                HttpStatusCode: 400,
                Source: ShopeeErrorSource.ClientInput,
                IsRetryable: false,
                RequiresManualIntervention: true,
                BlocksAutomation: false,
                PreservesProxyIp: true,
                SuggestedCooldown: null,
                Classification: "BAD_REQUEST_400",
                OperatorGuidance: "Dữ liệu đầu vào hoặc định dạng yêu cầu không hợp lệ (400). Kiểm tra lại thông tin trước khi gửi.");
        }

        return new ShopeeAuthErrorInfo(
            RawCode: string.IsNullOrWhiteSpace(code) ? "UNKNOWN" : code,
            HttpStatusCode: httpStatusCode,
            Source: ShopeeErrorSource.Unknown,
            IsRetryable: false,
            RequiresManualIntervention: true,
            BlocksAutomation: true,
            PreservesProxyIp: true,
            SuggestedCooldown: null,
            Classification: "UNCLASSIFIED_ERROR",
            OperatorGuidance: "Lỗi chưa xác định được nguyên nhân (UNKNOWN). Giữ nguyên trạng thái và kiểm tra log tương ứng Correlation ID.");
    }
}
