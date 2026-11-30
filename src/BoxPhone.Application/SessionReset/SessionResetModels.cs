namespace BoxPhone.Application.SessionReset;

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
    bool?   ForceReinstallApks    = null);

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
