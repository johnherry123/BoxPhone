using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>
/// Verifies a freshly rotated public IP (different from the old one, not hosting/datacenter,
/// latency and timezone acceptable) with retry. Lets the runtime depend on a contract
/// instead of the concrete networking implementation.
/// </summary>
public interface IIpAuditor
{
    ValueTask<IpAuditOutcome> VerifyWithRetryAsync(
        IUpstreamProxy    proxy,
        string            oldIp,
        string            deviceTimezone,
        int               maxRetries  = 3,
        int               baseDelayMs = 2_000,
        CancellationToken ct          = default);
}
