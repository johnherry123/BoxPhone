namespace BoxPhone.Server.Api;

public sealed record UpsertProfileTemplateRequest(
    string? Name                        = null,
    bool?   IsApproved                  = null,
    string? TargetPackagesCsv           = null,
    string? Locale                      = null,
    string? DefaultTimezone             = null,
    bool?   RotateSsaidAndGaid          = null,
    bool?   ClearWebViewAndClipboard    = null,
    bool?   ForceReinstallApks          = null,
    bool?   AutoResetAfterOrderCaptured = null);

public sealed record UpdateDeviceSessionPolicyRequest(
    string? ApprovedTemplateId          = null,
    bool?   AutoResetAfterOrderCaptured = null);

public sealed record BatchSessionResetRequest(
    IReadOnlyList<string> Serials,
    string?               TemplateId   = null,
    string?               ResetPurpose = null,
    bool?                 Confirmed    = null);
