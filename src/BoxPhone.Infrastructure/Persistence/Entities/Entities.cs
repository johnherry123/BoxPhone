// ===========================================================================
// BoxPhone.Infrastructure.Persistence.Entities
// ===========================================================================
namespace BoxPhone.Infrastructure.Persistence.Entities;

public sealed class DeviceEntity
{
    public string  Serial          { get; set; } = string.Empty;
    public string  Model           { get; set; } = string.Empty;
    public string  Manufacturer    { get; set; } = string.Empty;
    public int     ScreenWidth     { get; set; }
    public int     ScreenHeight    { get; set; }
    // Phase 5: canonical columns matching Phase 5 spec
    public string? DisplayName       { get; set; }
    public string? AssignedProxyId   { get; set; }
    public string? TargetPackage     { get; set; }
    public string? LastKnownIp       { get; set; }
    public string  NetworkMode       { get; set; } = "pc-proxy"; // Default strict proxy-isolated mode (locked by HardKillSwitch until proxy assigned)
    public string? LastKnownIsp      { get; set; }
    public string? LastKnownTimezone { get; set; }
    public string? ApprovedTemplateId          { get; set; }
    public bool    AutoResetAfterOrderCaptured { get; set; }
    // Legacy columns kept for backward compat with existing tests
    public string? ProxyProfileId  { get; set; }
    public string? Notes           { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
}

public sealed class ProxyProfileEntity
{
    public string  Id             { get; set; } = Guid.NewGuid().ToString();
    public string  Name           { get; set; } = string.Empty;
    public string  Type           { get; set; } = string.Empty;  // "ExternalSocks5" | "DcomHiLink"
    public string  Host           { get; set; } = string.Empty;
    public int     Port           { get; set; }
    public string? Username       { get; set; }
    public string? Password       { get; set; }  // Encrypted (DPAPI)
    public string? ResetLinkUrl   { get; set; }
    public string? RotationUrl    { get; set; }  // Phase 5: HTTP rotation trigger URL
    public string? ModemGatewayIp    { get; set; }  // Phase 5: HiLink modem LAN IP
    public string? LocalNicIp        { get; set; }
    public int     AutoRotateMinutes { get; set; } = 0; // 0 = manual only; >0 = cron rotate every N min
    public string? LastPublicIp      { get; set; }
    public string? LastIsp           { get; set; }
    public string? LastTimezone      { get; set; }
    public bool    IsHealthy         { get; set; } = true;
    public DateTimeOffset? LastRotatedUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class IpHistoryEntity
{
    public long           Id           { get; set; }
    public string         DeviceSerial { get; set; } = string.Empty;
    public string         Ip           { get; set; } = string.Empty;
    public string         Asn          { get; set; } = string.Empty;
    public string         Isp          { get; set; } = string.Empty;
    public int            LatencyMs    { get; set; }
    public bool           WasVerified  { get; set; }
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WorkflowDefinitionEntity
{
    public string  Id          { get; set; } = Guid.NewGuid().ToString();
    public string  Name        { get; set; } = string.Empty;
    public string  TargetApp   { get; set; } = string.Empty; // "shopee" | "tiktok"
    public string  JsonContent { get; set; } = string.Empty; // Workflow DSL JSON
    public DateTimeOffset CreatedUtc  { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ModifiedUtc { get; set; } = DateTimeOffset.UtcNow;
}

