// ===========================================================================
// BoxPhone.Infrastructure.Persistence.Entities — Session Reset & Approved Templates
// ===========================================================================
namespace BoxPhone.Infrastructure.Persistence.Entities;

/// <summary>
/// Operator-approved device configuration &amp; APK package profile applied during Step 3 &amp; Step 4
/// of <c>DeviceSessionResetOrchestrator</c>. Step 3 refuses execution unless <see cref="IsApproved"/> is <c>true</c>.
/// </summary>
public sealed class ApprovedProfileTemplateEntity
{
    public string          Id                          { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string          Name                        { get; set; } = string.Empty;
    public bool            IsApproved                  { get; set; }
    /// <summary>Comma-separated Android package names (e.g. <c>com.shopee.vn</c>).</summary>
    public string          TargetPackagesCsv           { get; set; } = "com.shopee.vn";
    public string          Locale                      { get; set; } = "vi-VN";
    public string          DefaultTimezone             { get; set; } = "Asia/Ho_Chi_Minh";
    public bool            RotateSsaidAndGaid          { get; set; } = false;
    public bool            ClearWebViewAndClipboard    { get; set; } = true;
    /// <summary>
    /// When <c>false</c> (recommended Smart Fast-Wipe production mode), Step 3 wipes all app data,
    /// cache, SDCard storage, and Keystore keys via <c>pm clear</c> while preserving the installed APK
    /// and natural <c>firstInstallTime</c> (only auto-installing from PC if the package is missing).
    /// When <c>true</c>, Step 3 uninstalls the package and Step 4 pushes &amp; reinstalls APKs over USB.
    /// </summary>
    public bool            ForceReinstallApks          { get; set; } = true;
    public bool            AutoResetAfterOrderCaptured { get; set; }
    public string?         ApprovedBy                  { get; set; }
    public DateTimeOffset? ApprovedUtc                 { get; set; }
    public DateTimeOffset  CreatedUtc                  { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Immutable audit record written at the conclusion of every 6-step session reset run.
/// </summary>
public sealed class SessionResetAuditEntity
{
    public long           Id                         { get; set; }
    public string         DeviceSerial               { get; set; } = string.Empty;
    public string         TemplateId                 { get; set; } = string.Empty;
    public string         TemplateName               { get; set; } = string.Empty;
    public string         TriggerSource              { get; set; } = "Manual";
    public string?        FinalizedOrderSn           { get; set; }
    public string         OldIp                      { get; set; } = string.Empty;
    public string         NewIp                      { get; set; } = string.Empty;
    public string         NewIsp                     { get; set; } = string.Empty;
    public string         SyncedTimezone             { get; set; } = string.Empty;
    public string         ReinstalledPackagesCsv     { get; set; } = string.Empty;
    public bool           PlayStoreInstallerVerified { get; set; }
    public bool           InDeviceIpVerified         { get; set; }
    public bool           AppLaunchAndFrameVerified  { get; set; }
    public bool           Success                    { get; set; }
    public int            FailedStep                 { get; set; }
    public string?        FailureReason              { get; set; }
    public long           DurationMs                 { get; set; }
    public DateTimeOffset StartedUtc                 { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CompletedUtc               { get; set; } = DateTimeOffset.UtcNow;
}
