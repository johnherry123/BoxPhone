namespace BoxPhone.Server.Api;

public sealed record StartAuthSessionRequest(
    string? AccountHint,
    string? Market = "VN",
    string? CorrelationId = null);

public sealed record AuthCorrelationRequest(string? CorrelationId = null);

public sealed record MarkOtpSentRequest(
    int?    OtpTtlSeconds = null,
    int?    ResendCooldownSeconds = null,
    string? CorrelationId = null);

public sealed record BeginOtpVerifyRequest(
    int?    OtpLength = null,
    string? CorrelationId = null);

public sealed record AuthProviderOutcomeRequest(
    string? ErrorCode,
    int?    HttpStatusCode = null,
    string? Message = null,
    int?    RetryAfterSeconds = null,
    string? CorrelationId = null);

public sealed record CancelAuthSessionRequest(string? Reason = null);
