// ===========================================================================
// BoxPhone.Runtime.Workflow â€” Workflow DSL (JSON) + validation
//
// A workflow is a list of steps executed one after the other on ONE phone:
//
//   {
//     "name": "shopee-buy",
//     "targetApp": "shopee",
//     "vars": { "keyword": "tai nghe" },
//     "steps": [
//       { "op": "open_app",  "package": "com.shopee.vn" },
//       { "op": "wait_text", "text": "Mua ngay", "timeoutMs": 15000 },
//       { "op": "tap_text",  "text": "Mua ngay" },
//       { "op": "tap_text",  "text": "Äáº·t hÃ ng", "idempotent": false }
//     ]
//   }
//
// Placeholders {{serial}} and {{var}} (from "vars") are substituted in text fields.
// ===========================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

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

public static partial class WorkflowParser
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    [GeneratedRegex(@"^[A-Za-z0-9_.]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageRegex();

    public static (WorkflowDefinition? Definition, IReadOnlyList<string> Errors) Parse(string? json)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
            return (null, ["Workflow JSON is empty."]);

        WorkflowDefinition? def;
        try { def = JsonSerializer.Deserialize<WorkflowDefinition>(json, JsonOpts); }
        catch (JsonException ex) { return (null, [$"Invalid JSON: {ex.Message}"]); }

        if (def is null) return (null, ["Workflow JSON is empty."]);
        if (def.Steps.Count == 0) errors.Add("Workflow has no steps.");

        for (int i = 0; i < def.Steps.Count; i++)
            ValidateStep(def.Steps[i], i, errors);

        return errors.Count == 0 ? (def, errors) : (null, errors);
    }

    private static void ValidateStep(WorkflowStep s, int i, List<string> errors)
    {
        string at = $"step {i} ({s.Op})";
        string op = (s.Op ?? string.Empty).Trim().ToLowerInvariant();
        s.Op = op;

        if (!WorkflowOps.All.Contains(op))
        {
            errors.Add($"step {i}: unknown op '{s.Op}'. Allowed: {string.Join(", ", WorkflowOps.All)}.");
            return;
        }

        static bool Norm(double v) => v is >= 0 and <= 1;
        static bool Point(double[]? p) => p is { Length: 2 } && Norm(p[0]) && Norm(p[1]);

        switch (op)
        {
            case WorkflowOps.OpenApp:
            case WorkflowOps.ForceStop:
                if (string.IsNullOrWhiteSpace(s.Package) || !PackageRegex().IsMatch(s.Package))
                    errors.Add($"{at}: 'package' must be an Android package id (letters, digits, '.', '_').");
                break;
            case WorkflowOps.Wait:
                if (s.Ms is null or < 0 or > 600_000) errors.Add($"{at}: 'ms' must be 0..600000.");
                break;
            case WorkflowOps.Tap:
                if (s.X is null || s.Y is null || !Norm(s.X.Value) || !Norm(s.Y.Value))
                    errors.Add($"{at}: 'x' and 'y' must be normalized 0..1.");
                break;
            case WorkflowOps.TapRepeat:
                if (s.X is null || s.Y is null || !Norm(s.X.Value) || !Norm(s.Y.Value))
                    errors.Add($"{at}: 'x' and 'y' must be normalized 0..1.");
                if (s.MaxMs is null or <= 0 or > 600_000) errors.Add($"{at}: 'maxMs' must be 1..600000.");
                break;
            case WorkflowOps.TapText:
            case WorkflowOps.WaitText:
            case WorkflowOps.AssertText:
            case WorkflowOps.AssertNoText:
            case WorkflowOps.InputText:
                if (string.IsNullOrEmpty(s.Text)) errors.Add($"{at}: 'text' is required.");
                break;
            case WorkflowOps.Swipe:
                if (!Point(s.From) || !Point(s.To)) errors.Add($"{at}: 'from' and 'to' must be [x,y] normalized 0..1.");
                break;
            case WorkflowOps.Key:
                if (s.Code is null or < 0 or > 400) errors.Add($"{at}: 'code' must be an Android keycode (0..400).");
                break;
            case WorkflowOps.WaitUntil:
                if (WorkflowTime.TryParseGmt7(s.Time, DateTimeOffset.UtcNow, out _) == false)
                    errors.Add($"{at}: 'time' must be 'yyyy-MM-ddTHH:mm:ss[.fff]' or 'HH:mm:ss' (GMT+7).");
                break;
        }
    }
}

