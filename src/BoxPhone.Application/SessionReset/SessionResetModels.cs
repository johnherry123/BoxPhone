namespace BoxPhone.Application.SessionReset;

public static class SessionResetPurpose
{
    public const string Maintenance        = "Maintenance";
    public const string PrivacyWipe        = "PrivacyWipe";
    public const string AuthorizedHandover = "AuthorizedHandover";

    public static bool TryNormalize(string? raw, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = Maintenance;
            return true;
        }

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, Maintenance, StringComparison.OrdinalIgnoreCase))
        {
            normalized = Maintenance;
            return true;
        }
        if (string.Equals(trimmed, PrivacyWipe, StringComparison.OrdinalIgnoreCase))
        {
            normalized = PrivacyWipe;
            return true;
        }
        if (string.Equals(trimmed, AuthorizedHandover, StringComparison.OrdinalIgnoreCase))
        {
            normalized = AuthorizedHandover;
            return true;
        }

        normalized = string.Empty;
        return false;
    }
}

public sealed record SessionResetProgressDto(
    string         Serial,
    int            Step,
    int            TotalSteps,
    string         StepTitle,
    string         Status,
    bool           KillSwitchLocked,
    string         OldIp,
    string         NewIp,
    string         NewIsp,
    bool           ReadyForNextSession,
    string         Message,
    DateTimeOffset UpdatedUtc);

public sealed record SessionResetRequest(
    string? TemplateId            = null,
    string? TriggerSource         = "Manual",
    string? FinalOrderSnOrText    = null,
    string? NextShopeeUsername    = null,
    bool    ClearPreviousAccount  = true,
    bool?   ForceReinstallApks    = null,
    string? CustomerName          = null,
    string  ResetPurpose          = SessionResetPurpose.Maintenance,
    bool?   Confirmed             = null);

public sealed record SessionResetOutcome(
    bool                   Success,
    string                 Serial,
    int                    CompletedSteps,
    int                    FailedStep,
    string                 OldIp,
    string                 NewIp,
    string                 NewIsp,
    string                 SyncedTimezone,
    IReadOnlyList<string>  ReinstalledPackages,
    bool                   KillSwitchLocked,
    bool                   ReadyForNextSession,
    long                   DurationMs,
    string                 Message);
