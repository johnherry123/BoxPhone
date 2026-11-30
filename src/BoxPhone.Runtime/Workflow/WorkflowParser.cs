using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoxPhone.Runtime.Workflow;

public static partial class WorkflowParser
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageRegex();

    [GeneratedRegex(@"\{\{\s*[A-Za-z0-9_]+\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex VarPlaceholderRegex();

    public static bool IsValidPackageName(string? package) =>
        !string.IsNullOrWhiteSpace(package) && PackageRegex().IsMatch(package);

    private static bool ContainsVarTemplate(string? value) =>
        !string.IsNullOrEmpty(value) && VarPlaceholderRegex().IsMatch(value);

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
                if (string.IsNullOrWhiteSpace(s.Package) || (!ContainsVarTemplate(s.Package) && !IsValidPackageName(s.Package)))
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
                if (string.IsNullOrWhiteSpace(s.Time) || (!ContainsVarTemplate(s.Time) && !WorkflowTime.TryParseGmt7(s.Time, DateTimeOffset.UtcNow, out _)))
                    errors.Add($"{at}: 'time' must be 'yyyy-MM-ddTHH:mm:ss[.fff]' or 'HH:mm:ss' (GMT+7).");
                break;
        }
    }
}
