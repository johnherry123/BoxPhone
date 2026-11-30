namespace BoxPhone.Runtime.Workflow;

public static class WorkflowOps
{
    public const string OpenApp     = "open_app";
    public const string ForceStop   = "force_stop";
    public const string Wait        = "wait";
    public const string Think       = "think";
    public const string Tap         = "tap";
    public const string TapText     = "tap_text";
    public const string TapRepeat   = "tap_repeat";
    public const string Swipe       = "swipe";
    public const string InputText   = "input_text";
    public const string Key         = "key";
    public const string WaitText    = "wait_text";
    public const string AssertText  = "assert_text";
    public const string AssertNoText= "assert_no_text";
    public const string WaitUntil   = "wait_until";

    public static readonly IReadOnlyList<string> All =
    [
        OpenApp, ForceStop, Wait, Think, Tap, TapText, TapRepeat, Swipe,
        InputText, Key, WaitText, AssertText, AssertNoText, WaitUntil
    ];

    /// <summary>Ops that never touch the phone, so they may run while the network is locked.</summary>
    public static bool IsPassive(string op) => op is Wait or Think or WaitUntil;
}
