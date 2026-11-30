namespace BoxPhone.Runtime.Workflow;

public sealed class WorkflowDefinition
{
    public string Name      { get; set; } = string.Empty;
    public string TargetApp { get; set; } = string.Empty;

    /// <summary>How long a step may wait for the Kill-Switch to release before the run fails.</summary>
    public int  LockWaitMs  { get; set; } = 30_000;

    /// <summary>Insert a human think-time before taps / swipes (ignored for steps with "fast": true).</summary>
    public bool AutoThink   { get; set; } = true;

    /// <summary>
    /// When true (default), uiautomator dump (UiDump) is forbidden during live execution to avoid
    /// 60FPS live-stream hangs and Accessibility bot flags.
    /// </summary>
    public bool ProductionStealth { get; set; } = true;

    public Dictionary<string, string> Vars { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<WorkflowStep>         Steps { get; set; } = [];
}

public sealed class WorkflowStep
{
    public string   Op          { get; set; } = string.Empty;
    public string?  Label       { get; set; }
    public string?  Package     { get; set; }
    public string?  Text        { get; set; }
    public bool     Contains    { get; set; }
    public double?  X           { get; set; }
    public double?  Y           { get; set; }
    public double[]? From       { get; set; }
    public double[]? To         { get; set; }
    public int?     Ms          { get; set; }
    public int?     TimeoutMs   { get; set; }
    public int?     IntervalMs  { get; set; }
    public int?     MaxMs       { get; set; }
    public string?  Time        { get; set; }
    public int?     LeadMs      { get; set; }
    public int?     Code        { get; set; }
    public string?  Kind        { get; set; }
    public string?  UntilText   { get; set; }
    public bool     Fast        { get; set; }
    public bool     Optional    { get; set; }

    /// <summary>
    /// false = a repeat could duplicate a real-world effect (e.g. "Äáº·t hÃ ng"). If the run is
    /// interrupted (IP rotation) while this step is in flight it is NOT replayed automatically.
    /// </summary>
    public bool     Idempotent  { get; set; } = true;

    public WorkflowStep Clone() => (WorkflowStep)MemberwiseClone();
}
