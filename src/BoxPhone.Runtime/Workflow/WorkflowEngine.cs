// ===========================================================================
// BoxPhone.Runtime.Workflow — WorkflowEngine
//
// Executes a JSON workflow (see WorkflowModels.cs) on one phone.
//   • Taps / swipes go through IWorkflowDeviceOps (scrcpy control socket) with
//     HumanizerEngine jitter, hold times and Bezier swipes; "fast": true steps
//     skip humanisation (flash-sale spam taps).
//   • Every step that touches the phone first checks the Kill-Switch: a locked
//     network pauses the run (up to LockWaitMs) and then FAILS instead of acting.
//   • wait_until gives millisecond-accurate GMT+7 start times so many phones
//     can fire at the same instant.
// ===========================================================================
using System.Diagnostics;
using System.Text.RegularExpressions;
using BoxPhone.Runtime.Humanizer;

namespace BoxPhone.Runtime.Workflow;

public sealed partial class WorkflowEngine : IWorkflowRunner
{
    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(250);

    private readonly IWorkflowDeviceOps                       _ops;
    private readonly Func<HumanizerEngine>                    _humanizerFactory;
    private readonly ILogger?                                 _log;
    private readonly Func<DateTimeOffset>                     _clock;
    private readonly Func<TimeSpan, CancellationToken, Task>  _delay;

    public WorkflowEngine(IWorkflowDeviceOps ops, ILogger<WorkflowEngine>? log = null)
        : this(ops, log, null, null, null) { }

    internal WorkflowEngine(
        IWorkflowDeviceOps                       ops,
        ILogger?                                 log,
        Func<HumanizerEngine>?                   humanizerFactory,
        Func<DateTimeOffset>?                    clock,
        Func<TimeSpan, CancellationToken, Task>? delay)
    {
        _ops              = ops;
        _log              = log;
        _humanizerFactory = humanizerFactory ?? (() => new HumanizerEngine());   // Random is not thread-safe → one per run
        _clock            = clock ?? (() => DateTimeOffset.UtcNow);
        _delay            = delay ?? DefaultDelayAsync;
    }

    private sealed class RunContext(string serial, WorkflowDefinition def, HumanizerEngine humanizer,
                                    Dictionary<string, string> vars)
    {
        public string Serial { get; } = serial;
        public WorkflowDefinition Def { get; } = def;
        public HumanizerEngine Humanizer { get; } = humanizer;
        public Dictionary<string, string> Vars { get; } = vars;
        public (int W, int H)? Size { get; set; }
    }

    // -----------------------------------------------------------------------
    // Run loop
    // -----------------------------------------------------------------------
    public async Task<WorkflowRunResult> RunAsync(
        string serial, string workflowJson, int startAtStep, bool resumed,
        Action<int>? onStep, CancellationToken ct)
    {
        var (def, errors) = WorkflowParser.Parse(workflowJson);
        if (def is null)
            return WorkflowRunResult.Fail(-1, string.Join(" | ", errors), 0);
        if (startAtStep < 0 || startAtStep > def.Steps.Count)
            return WorkflowRunResult.Fail(startAtStep, $"startAtStep {startAtStep} is outside 0..{def.Steps.Count}.", 0);

        var vars = new Dictionary<string, string>(def.Vars, StringComparer.OrdinalIgnoreCase) { ["serial"] = serial };
        var ctx  = new RunContext(serial, def, _humanizerFactory(), vars);

        int done = startAtStep;
        for (int i = startAtStep; i < def.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            onStep?.Invoke(i);

            WorkflowStep step;
            try { step = Substitute(def.Steps[i], ctx); }
            catch (WorkflowStepException ex) { return WorkflowRunResult.Fail(i, ex.Message, done); }

            if (resumed && i == startAtStep && !step.Idempotent)
                return WorkflowRunResult.Fail(i,
                    $"Kịch bản bị gián đoạn đúng lúc đang chạy bước không-lặp-lại được ({step.Op}" +
                    $"{(step.Label is null ? "" : " / " + step.Label)}). Hãy kiểm tra thủ công rồi chạy tiếp, " +
                    "tránh thực hiện hai lần (ví dụ đặt hàng trùng).", done);

            _log?.LogDebug("[{S}] workflow step {I}/{N}: {Op} {Label}", serial, i, def.Steps.Count, step.Op, step.Label);

            // Safety invariant: Kill-Switch MUST fail the run even when step.Optional is true.
            if (!WorkflowOps.IsPassive(step.Op))
            {
                try { await EnsureNetworkAsync(ctx, ct); }
                catch (OperationCanceledException) { throw; }
                catch (WorkflowStepException ex) { return WorkflowRunResult.Fail(i, ex.Message, done); }
            }

            try
            {
                using var pin = !step.Idempotent
                    ? _ops.PinProxyForCriticalSection(ctx.Serial)
                    : NullPinLease.Instance;

                await ExecuteStepAsync(ctx, step, ct);
                done = i + 1;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (step.Optional)
                {
                    _log?.LogDebug("[{S}] optional step {I} ({Op}) skipped: {Msg}", serial, i, step.Op, ex.Message);
                    done = i + 1;
                    continue;
                }
                string msg = ex is WorkflowStepException ? ex.Message : $"{step.Op}: {ex.Message}";
                return WorkflowRunResult.Fail(i, msg, done);
            }
        }

        onStep?.Invoke(def.Steps.Count);
        return WorkflowRunResult.Ok(def.Steps.Count);
    }

    // -----------------------------------------------------------------------
    // Steps
    // -----------------------------------------------------------------------
    private async Task ExecuteStepAsync(RunContext ctx, WorkflowStep s, CancellationToken ct)
    {
        switch (s.Op)
        {
            case WorkflowOps.OpenApp:
                await _ops.ShellAsync(
                    ctx.Serial,
                    $"act=$(cmd package resolve-activity --brief {s.Package} 2>/dev/null | tail -n 1); " +
                    $"if [ -n \"$act\" ] && [ \"$act\" != \"No activity found\" ]; then am start -n \"$act\"; " +
                    $"else am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p {s.Package}; fi",
                    ct);
                break;

            case WorkflowOps.ForceStop:
                await _ops.ShellAsync(ctx.Serial, $"am force-stop {s.Package}", ct);
                break;

            case WorkflowOps.Wait:
                await _delay(TimeSpan.FromMilliseconds(s.Ms ?? 0), ct);
                break;

            case WorkflowOps.Think:
                if (!s.Fast)
                {
                    var kind = Enum.TryParse<WorkflowActionType>(s.Kind, true, out var k) ? k : WorkflowActionType.NavigationWait;
                    await _delay(ctx.Humanizer.SampleThinkTimeMs(kind), ct);
                }
                break;

            case WorkflowOps.Tap:
            {
                await AutoThinkAsync(ctx, s, ct);
                float x = (float)s.X!.Value, y = (float)s.Y!.Value;
                await TapAsync(ctx, new RectangleF(x - 0.012f, y - 0.008f, 0.024f, 0.016f), s.Fast, ct);
                break;
            }

            case WorkflowOps.TapText:
            {
                var node = await WaitForNodeAsync(ctx, s.Text!, s.Contains, s.TimeoutMs ?? 8_000, ct);
                await AutoThinkAsync(ctx, s, ct);
                await TapAsync(ctx, await NodeBoundsAsync(ctx, node, ct), s.Fast, ct);
                break;
            }

            case WorkflowOps.TapRepeat:
                await TapRepeatAsync(ctx, s, ct);
                break;

            case WorkflowOps.Swipe:
                await AutoThinkAsync(ctx, s, ct);
                await SwipeAsync(ctx, s, ct);
                break;

            case WorkflowOps.InputText:
                await AutoThinkAsync(ctx, s, ct);
                await _ops.InputTextAsync(ctx.Serial, s.Text!, ct);
                break;

            case WorkflowOps.Key:
            {
                await _ops.InjectKeyAsync(ctx.Serial, new HardwareKey((AndroidKeyCode)s.Code!.Value, KeyAction.Down), ct);
                bool released = false;
                try
                {
                    await _delay(TimeSpan.FromMilliseconds(s.Fast ? 20 : 45), ct);
                    await _ops.InjectKeyAsync(ctx.Serial, new HardwareKey((AndroidKeyCode)s.Code!.Value, KeyAction.Up), ct);
                    released = true;
                }
                finally
                {
                    if (!released)
                    {
                        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        try
                        {
                            await _ops.InjectKeyAsync(ctx.Serial, new HardwareKey((AndroidKeyCode)s.Code!.Value, KeyAction.Up), cleanupCts.Token);
                        }
                        catch { /* best-effort key release */ }
                    }
                }
                break;
            }

            case WorkflowOps.WaitText:
                await WaitForNodeAsync(ctx, s.Text!, contains: true, s.TimeoutMs ?? 10_000, ct);
                break;

            case WorkflowOps.AssertText:
                if (!UiDump.ContainsText(await DumpAsync(ctx, ct), s.Text!))
                    throw new WorkflowStepException($"assert_text thất bại: không thấy '{s.Text}' trên màn hình.");
                break;

            case WorkflowOps.AssertNoText:
                if (UiDump.ContainsText(await DumpAsync(ctx, ct), s.Text!))
                    throw new WorkflowStepException($"assert_no_text thất bại: vẫn thấy '{s.Text}' trên màn hình.");
                break;

            case WorkflowOps.WaitUntil:
                await WaitUntilAsync(s, ct);
                break;

            default:
                throw new WorkflowStepException($"Unsupported op '{s.Op}'.");
        }
    }

    private async Task AutoThinkAsync(RunContext ctx, WorkflowStep s, CancellationToken ct)
    {
        if (s.Fast || !ctx.Def.AutoThink) return;
        await _delay(ctx.Humanizer.SampleThinkTimeMs(WorkflowActionType.TapButton), ct);
    }

    // -----------------------------------------------------------------------
    // Network safety
    // -----------------------------------------------------------------------
    private async Task EnsureNetworkAsync(RunContext ctx, CancellationToken ct)
    {
        if (!_ops.IsNetworkLocked(ctx.Serial)) return;

        var deadline = _clock() + TimeSpan.FromMilliseconds(Math.Max(0, ctx.Def.LockWaitMs));
        while (_ops.IsNetworkLocked(ctx.Serial))
        {
            if (_clock() >= deadline)
                throw new WorkflowStepException(
                    "Kill-Switch đang khóa mạng của máy — dừng kịch bản để không thao tác khi chưa có IP proxy an toàn.");
            await _delay(LockPoll, ct);
        }
    }

    // -----------------------------------------------------------------------
    // UI helpers
    // -----------------------------------------------------------------------
    private async Task<IReadOnlyList<UiNode>> DumpAsync(RunContext ctx, CancellationToken ct)
    {
        if (ctx.Def.ProductionStealth)
            throw new WorkflowStepException(
                "ProductionStealth mode cấm gọi uiautomator dump (UiDump) để tránh treo trên livestream 60FPS và tránh bật cờ Accessibility.");
        return UiDump.Parse(await _ops.DumpUiXmlAsync(ctx.Serial, ct));
    }

    private async Task<(int W, int H)> SizeAsync(RunContext ctx, CancellationToken ct)
    {
        if (ctx.Size is { } sz) return sz;
        var (w, h) = await _ops.GetDeviceSizeAsync(ctx.Serial, ct);
        if (w <= 0 || h <= 0) throw new WorkflowStepException("Không đọc được độ phân giải thật của máy.");
        ctx.Size = (w, h);
        return (w, h);
    }

    private async Task<UiNode> WaitForNodeAsync(RunContext ctx, string query, bool contains, int timeoutMs, CancellationToken ct)
    {
        var (w, h)   = await SizeAsync(ctx, ct);
        var deadline = _clock() + TimeSpan.FromMilliseconds(timeoutMs);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var node = UiDump.Find(await DumpAsync(ctx, ct), query, contains, w, h);
            if (node is not null) return node;

            if (_clock() >= deadline)
                throw new WorkflowStepException($"Không thấy '{query}' trên màn hình sau {timeoutMs} ms.");
            await _delay(TimeSpan.FromMilliseconds(300), ct);
        }
    }

    private async Task<RectangleF> NodeBoundsAsync(RunContext ctx, UiNode n, CancellationToken ct)
    {
        var (w, h) = await SizeAsync(ctx, ct);
        return new RectangleF(n.Left / (float)w, n.Top / (float)h, n.Width / (float)w, n.Height / (float)h);
    }

    // -----------------------------------------------------------------------
    // Input
    // -----------------------------------------------------------------------
    private async Task TapAsync(RunContext ctx, RectangleF bbox, bool fast, CancellationToken ct)
    {
        HardwareTouch down = ctx.Humanizer.SampleBoundingBoxTarget(bbox);

        down = down with
        {
            NormX       = Math.Clamp(down.NormX, 0f, 1f),
            NormY       = Math.Clamp(down.NormY, 0f, 1f),
            PressureRaw = fast
                ? Math.Clamp(down.PressureRaw > 0 ? down.PressureRaw : Random.Shared.Next(135, 195), 115, 210)
                : Math.Clamp(down.PressureRaw > 0 ? down.PressureRaw : Random.Shared.Next(130, 215), 115, 225),
            Phase       = TouchPhase.Begin
        };

        await _ops.InjectTouchAsync(ctx.Serial, down, ct);
        HardwareTouch lastTouch = down;
        bool released = false;
        try
        {
            TimeSpan hold = fast
                ? TimeSpan.FromMilliseconds(Random.Shared.Next(22, 43))
                : ctx.Humanizer.GenerateTouchHoldDuration();

            if (!fast && hold.TotalMilliseconds >= 35.0)
            {
                double split       = 0.42 + Random.Shared.NextDouble() * 0.24;
                TimeSpan firstHalf = TimeSpan.FromMilliseconds(hold.TotalMilliseconds * split);
                TimeSpan secondHalf = hold - firstHalf;

                await _delay(firstHalf, ct);

                float dx = (float)((Random.Shared.NextDouble() - 0.5) * 0.0032);
                float dy = (float)((Random.Shared.NextDouble() - 0.5) * 0.0022);
                int driftPressure = Math.Clamp(down.PressureRaw + Random.Shared.Next(-12, 13), 100, 225);
                var moveTouch = down with
                {
                    NormX       = Math.Clamp(down.NormX + dx, 0f, 1f),
                    NormY       = Math.Clamp(down.NormY + dy, 0f, 1f),
                    PressureRaw = driftPressure,
                    Phase       = TouchPhase.Move
                };
                await _ops.InjectTouchAsync(ctx.Serial, moveTouch, ct);
                lastTouch = moveTouch;

                if (secondHalf > TimeSpan.Zero)
                    await _delay(secondHalf, ct);
            }
            else
            {
                await _delay(hold, ct);
            }

            await _ops.InjectTouchAsync(ctx.Serial, lastTouch with { PressureRaw = 0, Phase = TouchPhase.End }, ct);
            released = true;
        }
        finally
        {
            if (!released)
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await _ops.InjectTouchAsync(ctx.Serial, lastTouch with { PressureRaw = 0, Phase = TouchPhase.End }, cleanupCts.Token);
                }
                catch { /* best-effort touch release */ }
            }
        }
    }

    private async Task SwipeAsync(RunContext ctx, WorkflowStep s, CancellationToken ct)
    {
        var from = new PointF((float)s.From![0], (float)s.From![1]);
        var to   = new PointF((float)s.To![0],   (float)s.To![1]);

        IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)> path = s.Fast
            ? LinearSwipe(from, to)
            : ctx.Humanizer.SampleSwipeSequence(from, to, SwipeProfile.Default);

        HardwareTouch? activeTouch = null;
        try
        {
            foreach (var (touch, delay) in path)
            {
                if (delay > TimeSpan.Zero) await _delay(delay, ct);
                var normalized = touch with
                {
                    NormX = Math.Clamp(touch.NormX, 0f, 1f),
                    NormY = Math.Clamp(touch.NormY, 0f, 1f)
                };
                await _ops.InjectTouchAsync(ctx.Serial, normalized, ct);
                activeTouch = normalized.Phase == TouchPhase.End ? null : normalized;
            }
        }
        finally
        {
            if (activeTouch is { } dangling)
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await _ops.InjectTouchAsync(ctx.Serial, dangling with { PressureRaw = 0, Phase = TouchPhase.End }, cleanupCts.Token);
                }
                catch { /* best-effort touch release */ }
            }
        }
    }

    private static IReadOnlyList<(HardwareTouch, TimeSpan)> LinearSwipe(PointF a, PointF b)
    {
        const int steps = 6;
        var list = new List<(HardwareTouch, TimeSpan)>(steps + 2)
        {
            (new HardwareTouch(0, a.X, a.Y, 190, TouchPhase.Begin), TimeSpan.Zero)
        };
        for (int i = 1; i <= steps; i++)
        {
            float t = i / (float)(steps + 1);
            list.Add((new HardwareTouch(0, a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, 170, TouchPhase.Move),
                      TimeSpan.FromMilliseconds(12)));
        }
        list.Add((new HardwareTouch(0, b.X, b.Y, 0, TouchPhase.End), TimeSpan.FromMilliseconds(8)));
        return list;
    }

    private async Task TapRepeatAsync(RunContext ctx, WorkflowStep s, CancellationToken ct)
    {
        float x = (float)s.X!.Value, y = (float)s.Y!.Value;
        float bw = 0.024f, bh = 0.014f;
        float bx = Math.Clamp(x - bw / 2f, 0f, Math.Max(0f, 1f - bw));
        float by = Math.Clamp(y - bh / 2f, 0f, Math.Max(0f, 1f - bh));
        var bbox       = new RectangleF(bx, by, Math.Min(bw, 1f - bx), Math.Min(bh, 1f - by));
        int baseMs     = Math.Max(20, s.IntervalMs ?? 100);
        var checkEvery = TimeSpan.FromMilliseconds(1_000);
        var deadline   = _clock() + TimeSpan.FromMilliseconds(s.MaxMs!.Value);
        var nextCheck  = _clock() + checkEvery;

        while (_clock() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await EnsureNetworkAsync(ctx, ct);
            await TapAsync(ctx, bbox, fast: true, ct);

            if (s.UntilText is not null && _clock() >= nextCheck)
            {
                if (UiDump.ContainsText(await DumpAsync(ctx, ct), s.UntilText)) return;
                nextCheck = _clock() + checkEvery;
            }

            // Jitter interval slightly (0.76x..1.14x, avg ~0.95x) so repeated taps are non-metronomic
            int jitterMs = Math.Max(15, (int)Math.Round(baseMs * (0.76 + Random.Shared.NextDouble() * 0.38)));
            await _delay(TimeSpan.FromMilliseconds(jitterMs), ct);
        }

        if (s.UntilText is not null &&
            !UiDump.ContainsText(await DumpAsync(ctx, ct), s.UntilText))
            throw new WorkflowStepException($"tap_repeat hết {s.MaxMs} ms mà chưa thấy '{s.UntilText}'.");
    }

    // -----------------------------------------------------------------------
    // Timing
    // -----------------------------------------------------------------------
    private async Task WaitUntilAsync(WorkflowStep s, CancellationToken ct)
    {
        if (!WorkflowTime.TryParseGmt7(s.Time, _clock(), out var target))
            throw new WorkflowStepException($"wait_until: thời gian '{s.Time}' không hợp lệ.");

        target -= TimeSpan.FromMilliseconds(Math.Max(0, s.LeadMs ?? 0));

        var late = _clock() - target;
        if (late > TimeSpan.FromMinutes(2))
            throw new WorkflowStepException($"wait_until: thời điểm {target:O} đã qua {late.TotalSeconds:F0}s — bỏ qua để tránh chạy sai giờ.");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = target - _clock();
            if (remaining <= TimeSpan.Zero) return;

            TimeSpan slice = remaining > TimeSpan.FromMilliseconds(80)
                ? TimeSpan.FromMilliseconds(Math.Min(1_000, (remaining - TimeSpan.FromMilliseconds(40)).TotalMilliseconds))
                : TimeSpan.FromMilliseconds(1);   // final approach → busy-wait (see DefaultDelayAsync)
            await _delay(slice, ct);
        }
    }

    private static async Task DefaultDelayAsync(TimeSpan span, CancellationToken ct)
    {
        if (span <= TimeSpan.Zero) return;
        if (span <= TimeSpan.FromMilliseconds(3))
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < span)
            {
                ct.ThrowIfCancellationRequested();
                Thread.SpinWait(60);
            }
            return;
        }
        await Task.Delay(span, ct);
    }

    // -----------------------------------------------------------------------
    // {{variables}}
    // -----------------------------------------------------------------------
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex VarRegex();

    private static WorkflowStep Substitute(WorkflowStep src, RunContext ctx)
    {
        var s = src.Clone();
        s.Text      = Sub(s.Text, ctx);
        s.Package   = Sub(s.Package, ctx);
        s.Time      = Sub(s.Time, ctx);
        s.Kind      = Sub(s.Kind, ctx);
        s.UntilText = Sub(s.UntilText, ctx);
        s.Label     = Sub(s.Label, ctx);

        // Re-validate substituted parameters to prevent shell injection via {{var}} in Package or invalid Time
        if ((s.Op == WorkflowOps.OpenApp || s.Op == WorkflowOps.ForceStop) &&
            !WorkflowParser.IsValidPackageName(s.Package))
        {
            throw new WorkflowStepException($"Package '{s.Package}' sau khi thế biến không hợp lệ.");
        }

        if (s.Op == WorkflowOps.WaitUntil &&
            !WorkflowTime.TryParseGmt7(s.Time, DateTimeOffset.UtcNow, out _))
        {
            throw new WorkflowStepException($"wait_until time '{s.Time}' sau khi thế biến không hợp lệ.");
        }

        return s;
    }

    private static string? Sub(string? value, RunContext ctx)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("{{", StringComparison.Ordinal)) return value;
        return VarRegex().Replace(value, m =>
            ctx.Vars.TryGetValue(m.Groups[1].Value, out var v)
                ? v
                : throw new WorkflowStepException($"Biến '{{{{{m.Groups[1].Value}}}}}' chưa được khai báo trong \"vars\"."));
    }
}
