namespace BoxPhone.Server.Api;

// DTO records
public sealed record CreateProxyRequest(
    string  Name,
    string  Type,
    string  Host,
    int     Port,
    string? Username       = null,
    string? Password       = null,
    string? ResetLinkUrl   = null,
    string? RotationUrl    = null,
    string? ModemGatewayIp = null,
    string? LocalNicIp     = null);

public sealed record UpdateProxyRequest(
    string? Name              = null,
    string? Host              = null,
    int?    Port              = null,
    string? Username          = null,
    string? Password          = null,
    string? ResetLinkUrl      = null,
    string? RotationUrl       = null,
    string? ModemGatewayIp    = null,
    string? LocalNicIp        = null,
    int?    AutoRotateMinutes = null);

public sealed record UpsertWorkflowRequest(
    string Name,
    string TargetApp,
    string JsonContent);

public sealed record SmartProxySetupRequest(
    string        RawList,
    string?       DefaultResetUrl   = null,
    int?          AutoRotateMinutes = 0,
    string?       Protocol          = "auto",
    List<string>? TargetSerials     = null);
