namespace BoxPhone.Shared.Models;

/// <summary>Kết quả xoay IP.</summary>
public sealed record IpRotationResult(
    bool   Success,
    string NewIp,
    string OldIp,
    string Asn,
    string Isp,
    bool   IsMobileOrResidential,
    int    LatencyMs,
    string TimezoneId,
    string? FailureReason = null
);

/// <summary>Loại proxy thượng nguồn (tất cả đều định tuyến từ PC qua cáp USB xuống điện thoại).</summary>
public enum ProxyType { ExternalSocks5, DcomHiLink, ExternalHttp, DirectPc, PcVpnAdapter }

/// <summary>Lý do kích hoạt Kill-Switch.</summary>
public enum KillReason
{
    ProxyDisconnected,
    IpRotationInProgress,
    AsnValidationFailed,
    TimezoneCheckFailed,
    LatencyCheckFailed,
    ManualOverride
}

/// <summary>Trạng thái Kill-Switch.</summary>
public enum KillSwitchState { Active, Released }

/// <summary>Result of the full IP audit (verification + retries) after a rotation.</summary>
public sealed record IpAuditOutcome(
    bool             ShouldRelease,
    IpRotationResult FinalResult,
    int              AttemptsTaken
);
