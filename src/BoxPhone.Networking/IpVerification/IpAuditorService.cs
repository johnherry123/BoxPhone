// ===========================================================================
// BoxPhone.Networking.IpVerification — IpAuditorService
//
// Orchestrator xác thực IP sau khi xoay:
//   1. Gọi VerifyAndEnrichAsync (AsnValidator nội bộ) qua proxy mới.
//   2. Retry tối đa maxRetries lần với back-off mũ (2s, 4s, 8s).
//   3. Chỉ trả ShouldRelease = true khi 100% bài kiểm định đều qua:
//        • IP mới KHÁC IP cũ.
//        • hosting = false.
//        • ASN không thuộc danh sách Datacenter/Cloud.
//        • Latency ≤ 300ms.
//        • Timezone tương thích (nếu deviceTimezone được cung cấp).
// ===========================================================================
namespace BoxPhone.Networking.IpVerification;

/// <summary>
/// Kết quả kiểm định IP hoàn chỉnh sau khi xoay.
/// </summary>
public sealed record IpAuditOutcome(
    bool            ShouldRelease,
    IpRotationResult FinalResult,
    int             AttemptsTaken
);

/// <summary>
/// Orchestrator retry cho quá trình xác thực IP sau xoay.
/// Inject vào DI container như Singleton.
/// </summary>
public sealed class IpAuditorService
{
    private readonly ILogger<IpAuditorService> _log;
    private readonly AsnValidator              _asnValidator;

    public IpAuditorService(ILogger<IpAuditorService> log)
    {
        _log          = log;
        _asnValidator = new AsnValidator();
    }

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Xác thực IP mới với retry loop:
    ///   • Mỗi lần gọi IpVerificationCore.VerifyAndEnrichAsync qua <paramref name="proxy"/>.
    ///   • Back-off: baseDelayMs × 2^(attempt-1) (2s, 4s, 8s, ...).
    ///   • Trả về ngay khi thành công; sau maxRetries lần thất bại trả ShouldRelease=false.
    /// </summary>
    public async ValueTask<IpAuditOutcome> VerifyWithRetryAsync(
        IUpstreamProxy    proxy,
        string            oldIp,
        string            deviceTimezone,
        int               maxRetries    = 3,
        int               baseDelayMs   = 2_000,
        CancellationToken ct            = default)
    {
        IpRotationResult? lastResult = null;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            _log.LogInformation(
                "[IpAudit] Attempt {A}/{Max}: verifying new IP via {ProxyType}...",
                attempt, maxRetries, proxy.Type);

            try
            {
                // ── Lấy IP hiện tại qua proxy ─────────────────────────────────
                string currentIp;
                try
                {
                    currentIp = await proxy.GetCurrentPublicIpAsync(ct);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex,
                        "[IpAudit] Attempt {A}: failed to get current IP — proxy may still be connecting.",
                        attempt);
                    lastResult = new IpRotationResult(
                        false, string.Empty, oldIp,
                        string.Empty, string.Empty, false, 0, string.Empty,
                        $"Cannot reach IP check endpoint: {ex.Message}");
                    goto retry;
                }

                // ── Build preliminary result ────────────────────────────────────
                var preliminary = new IpRotationResult(
                    Success:               !string.Equals(currentIp, oldIp, StringComparison.Ordinal),
                    NewIp:                 currentIp,
                    OldIp:                 oldIp,
                    Asn:                   string.Empty,
                    Isp:                   string.Empty,
                    IsMobileOrResidential: true,
                    LatencyMs:             0,
                    TimezoneId:            string.Empty,
                    FailureReason:         null
                );

                if (!preliminary.Success)
                {
                    _log.LogWarning("[IpAudit] Attempt {A}: IP unchanged ({Ip}).", attempt, currentIp);
                    lastResult = preliminary with
                    {
                        FailureReason = $"IP unchanged after rotation (still {currentIp})"
                    };
                    goto retry;
                }

                // ── Enrich + validate via ASN / hosting / latency / timezone ─────
                IpRotationResult enriched = await _asnValidator.VerifyAndEnrichAsync(
                    preliminary, deviceTimezone, proxy, ct);

                if (enriched.Success)
                {
                    _log.LogInformation(
                        "[IpAudit] PASSED after {A} attempt(s). IP={Ip}, ASN={Asn}, " +
                        "ISP={Isp}, Latency={L}ms, TZ={Tz}",
                        attempt, enriched.NewIp, enriched.Asn,
                        enriched.Isp, enriched.LatencyMs, enriched.TimezoneId);

                    return new IpAuditOutcome(
                        ShouldRelease: true,
                        FinalResult:   enriched,
                        AttemptsTaken: attempt);
                }

                _log.LogWarning(
                    "[IpAudit] Attempt {A} FAILED: {Reason}",
                    attempt, enriched.FailureReason);
                lastResult = enriched;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[IpAudit] Attempt {A}: unexpected error.", attempt);
                lastResult = new IpRotationResult(
                    false, string.Empty, oldIp,
                    string.Empty, string.Empty, false, 0, string.Empty,
                    ex.Message);
            }

            retry:
            if (attempt < maxRetries)
            {
                int delayMs = baseDelayMs * (1 << (attempt - 1)); // 2s, 4s, 8s...
                _log.LogInformation(
                    "[IpAudit] Waiting {Delay}ms before retry {Next}...",
                    delayMs, attempt + 1);
                await Task.Delay(delayMs, ct);
            }
        }

        _log.LogError(
            "[IpAudit] FAILED after {Max} attempt(s). Kill-Switch remains ACTIVE. Last reason: {Reason}",
            maxRetries, lastResult?.FailureReason ?? "unknown");

        return new IpAuditOutcome(
            ShouldRelease: false,
            FinalResult:   lastResult ?? new IpRotationResult(
                false, string.Empty, oldIp,
                string.Empty, string.Empty, false, 0, string.Empty,
                $"All {maxRetries} verification attempts failed"),
            AttemptsTaken: maxRetries);
    }
}

