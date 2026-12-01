// ===========================================================================
// BoxPhone.Tests.Workflow — parser, UI dump, GMT+7 time, engine
// ===========================================================================
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Runtime.Workflow;

namespace BoxPhone.Tests.Workflow;

public sealed class WorkflowParserTests
{
    [Fact]
    public void Parse_ValidWorkflow_WithCommentsAndTrailingCommas()
    {
        const string json = """
        {
          // comment
          "name": "t", "targetApp": "shopee",
          "steps": [
            { "op": "open_app", "package": "com.shopee.vn", },
            { "op": "tap", "x": 0.5, "y": 0.5 },
            { "op": "swipe", "from": [0.5, 0.8], "to": [0.5, 0.3] },
            { "op": "wait_until", "time": "20:00:00" },
          ]
        }
        """;
        var (def, errors) = WorkflowParser.Parse(json);
        errors.Should().BeEmpty();
        def!.Steps.Should().HaveCount(4);
    }

    [Theory]
    [InlineData("""{ "steps": [ { "op": "format_disk" } ] }""", "unknown op")]
    [InlineData("""{ "steps": [ { "op": "open_app", "package": "com.x; rm -rf /" } ] }""", "package")]
    [InlineData("""{ "steps": [ { "op": "tap", "x": 1.5, "y": 0.2 } ] }""", "normalized")]
    [InlineData("""{ "steps": [ { "op": "wait_until", "time": "yesterday-ish" } ] }""", "time")]
    [InlineData("""{ "steps": [ { "op": "swipe", "from": [0.1], "to": [0.2, 0.3] } ] }""", "from")]
    [InlineData("""{ "steps": [ { "op": "tap_text" } ] }""", "text")]
    [InlineData("""{ "steps": [] }""", "no steps")]
    [InlineData("not json", "Invalid JSON")]
    [InlineData("", "empty")]
    public void Parse_InvalidWorkflow_ReportsError(string json, string expectedFragment)
    {
        var (def, errors) = WorkflowParser.Parse(json);
        def.Should().BeNull();
        errors.Should().Contain(e => e.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_NormalizesOpToLowerCase()
    {
        var (def, errors) = WorkflowParser.Parse("""{ "steps": [ { "op": "WAIT", "ms": 5 } ] }""");
        errors.Should().BeEmpty();
        def!.Steps[0].Op.Should().Be("wait");
    }
}

public sealed class WorkflowTimeTests
{
    [Fact]
    public void TimeOfDay_IsInterpretedInGmt7()
    {
        var now = DateTimeOffset.Parse("2026-12-11T18:00:00Z");   // = 2026-12-12 01:00 GMT+7
        WorkflowTime.TryParseGmt7("20:00:00", now, out var t).Should().BeTrue();
        t.Should().Be(DateTimeOffset.Parse("2026-12-12T20:00:00+07:00"));
    }

    [Fact]
    public void NaiveDateTime_IsGmt7_ExplicitOffsetIsKept()
    {
        var now = DateTimeOffset.UtcNow;
        WorkflowTime.TryParseGmt7("2026-12-12T00:00:00", now, out var local).Should().BeTrue();
        local.Offset.Should().Be(TimeSpan.FromHours(7));
        local.UtcDateTime.Should().Be(new DateTime(2026, 12, 11, 17, 0, 0, DateTimeKind.Utc));

        WorkflowTime.TryParseGmt7("2026-12-12T00:00:00Z", now, out var utc).Should().BeTrue();
        utc.Offset.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("25:61:00")]
    public void Garbage_IsRejected(string text)
        => WorkflowTime.TryParseGmt7(text, DateTimeOffset.UtcNow, out _).Should().BeFalse();
}

public sealed class UiDumpTests
{
    internal const string Xml = """
    UI hierchary garbage before
    <?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
    <hierarchy rotation="0">
      <node text="" resource-id="" class="android.widget.FrameLayout" clickable="false" bounds="[0,0][1000,2000]">
        <node text="Mua ngay" resource-id="com.shopee.vn:id/btn_buy" class="android.widget.TextView" clickable="false" bounds="[120,1810][880,1890]" />
        <node text="Mua ngay" resource-id="com.shopee.vn:id/btn_buy_container" class="android.widget.Button" clickable="true" bounds="[100,1800][900,1900]" />
        <node text="Mua ngay với voucher" resource-id="" class="android.widget.TextView" clickable="true" bounds="[100,1500][900,1600]" />
        <node text="Ẩn ngoài màn hình" resource-id="" class="android.widget.TextView" clickable="true" bounds="[100,2500][900,2600]" />
        <node text="" content-desc="Giỏ hàng" resource-id="" class="android.widget.ImageView" clickable="true" bounds="[900,50][990,140]" />
      </node>
    </hierarchy>
    UI hierchary dumped to: /dev/stdout
    """;

    [Fact]
    public void Parse_ToleratesNoise_AndReadsBounds()
    {
        var nodes = UiDump.Parse(Xml);
        nodes.Should().HaveCount(6);
        nodes.First(n => n.ContentDesc == "Giỏ hàng").Right.Should().Be(990);
    }

    [Fact]
    public void Find_PrefersExactThenClickable()
    {
        var nodes = UiDump.Parse(Xml);
        var n = UiDump.Find(nodes, "mua ngay", contains: true, 1000, 2000);
        n.Should().NotBeNull();
        n!.ResourceId.Should().EndWith("btn_buy_container");   // exact + clickable beats exact non-clickable & substring
    }

    [Fact]
    public void Find_ContainsOnlyWhenRequested()
    {
        var nodes = UiDump.Parse(Xml);
        UiDump.Find(nodes, "voucher", contains: false, 1000, 2000).Should().BeNull();
        UiDump.Find(nodes, "voucher", contains: true,  1000, 2000).Should().NotBeNull();
    }

    [Fact]
    public void Find_ByContentDesc_ById_AndIgnoresOffscreen()
    {
        var nodes = UiDump.Parse(Xml);
        UiDump.Find(nodes, "Giỏ hàng", false, 1000, 2000).Should().NotBeNull();
        UiDump.Find(nodes, "id:btn_buy_container", false, 1000, 2000).Should().NotBeNull();
        UiDump.Find(nodes, "Ẩn ngoài màn hình", false, 1000, 2000).Should().BeNull();
    }

    [Fact]
    public void Parse_GarbageOrEmpty_ReturnsEmpty()
    {
        UiDump.Parse(null).Should().BeEmpty();
        UiDump.Parse("no xml here").Should().BeEmpty();
        UiDump.Parse("<hierarchy><node").Should().BeEmpty();
    }
}

internal sealed class VirtualTime
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-12T10:00:00+07:00");
    public Task Delay(TimeSpan span, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Now += span;
        return Task.CompletedTask;
    }
}

internal sealed class FakeOps : IWorkflowDeviceOps
{
    public List<string>        Shell   { get; } = [];
    public List<HardwareTouch> Touches { get; } = [];
    public List<HardwareKey>   Keys    { get; } = [];
    public List<string>        Texts   { get; } = [];
    public Queue<string>       Dumps   { get; } = new();
    public string              LastDump{ get; set; } = UiDumpTests.Xml;
    public (int, int)          Size    { get; set; } = (1000, 2000);
    public Func<bool>          Locked  { get; set; } = () => false;

    public bool IsNetworkLocked(string serial) => Locked();
    public ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct) { Shell.Add(command); return ValueTask.FromResult(""); }
    public ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct)
    {
        if (Dumps.Count > 0) LastDump = Dumps.Dequeue();
        return ValueTask.FromResult(LastDump);
    }
    public ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct) => ValueTask.FromResult(Size);
    public ValueTask InjectTouchAsync(string serial, HardwareTouch touch, CancellationToken ct) { Touches.Add(touch); return ValueTask.CompletedTask; }
    public ValueTask InjectKeyAsync(string serial, HardwareKey key, CancellationToken ct) { Keys.Add(key); return ValueTask.CompletedTask; }
    public ValueTask InputTextAsync(string serial, string text, CancellationToken ct) { Texts.Add(text); return ValueTask.CompletedTask; }
}

public sealed class WorkflowEngineTests
{
    private static (WorkflowEngine Engine, FakeOps Ops, VirtualTime Time) Make()
    {
        var ops = new FakeOps();
        var vt  = new VirtualTime();
        var eng = new WorkflowEngine(ops, null, () => new HumanizerEngine(seed: 7), () => vt.Now, vt.Delay);
        return (eng, ops, vt);
    }

    private static Task<WorkflowRunResult> Run(WorkflowEngine e, string stepsJson, string extra = "",
        int startAt = 0, bool resumed = false, Action<int>? onStep = null)
    {
        string stealthField = extra.Contains("productionStealth", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : "\"productionStealth\": false, ";
        return e.RunAsync("SER-1", $$"""{ {{stealthField}}{{extra}} "steps": [ {{stepsJson}} ] }""", startAt, resumed, onStep, CancellationToken.None);
    }

    [Fact]
    public async Task OpenApp_AndForceStop_UseShell()
    {
        var (e, ops, _) = Make();
        var r = await Run(e, """{ "op": "force_stop", "package": "com.shopee.vn" }, { "op": "open_app", "package": "com.shopee.vn" }""");
        r.Success.Should().BeTrue();
        ops.Shell.Should().Equal(
            "am force-stop com.shopee.vn",
            "act=$(cmd package resolve-activity --brief com.shopee.vn 2>/dev/null | tail -n 1); " +
            "if [ -n \"$act\" ] && [ \"$act\" != \"No activity found\" ]; then am start -n \"$act\"; " +
            "else am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.shopee.vn; fi");
    }

    [Fact]
    public async Task TapText_TapsInsideNode_DownThenUp()
    {
        var (e, ops, _) = Make();
        var r = await Run(e, """{ "op": "tap_text", "text": "Mua ngay" }""");

        r.Success.Should().BeTrue();
        ops.Touches.Should().HaveCountGreaterThanOrEqualTo(2);
        ops.Touches[0].Phase.Should().Be(TouchPhase.Begin);
        ops.Touches.Should().Contain(t => t.Phase == TouchPhase.Move);
        ops.Touches[^1].Phase.Should().Be(TouchPhase.End);
        ops.Touches[0].NormX.Should().BeInRange(0.10f, 0.90f);   // inside [100..900] / 1000
        ops.Touches[0].NormY.Should().BeInRange(0.90f, 0.95f);   // inside [1800..1900] / 2000
    }

    [Fact]
    public async Task LockedNetwork_FailsWithoutTouchingThePhone()
    {
        var (e, ops, _) = Make();
        ops.Locked = () => true;

        var r = await Run(e, """{ "op": "tap", "x": 0.5, "y": 0.5 }""", extra: """ "lockWaitMs": 1000, """);

        r.Success.Should().BeFalse();
        r.Error.Should().Contain("Kill-Switch");
        r.FailedStep.Should().Be(0);
        ops.Touches.Should().BeEmpty();
        ops.Shell.Should().BeEmpty();
    }

    [Fact]
    public async Task LockReleasedInTime_StepProceeds()
    {
        var (e, ops, vt) = Make();
        var releaseAt = vt.Now + TimeSpan.FromSeconds(2);
        ops.Locked = () => vt.Now < releaseAt;

        var r = await Run(e, """{ "op": "tap", "x": 0.5, "y": 0.5 }""", extra: """ "lockWaitMs": 10000, """);

        r.Success.Should().BeTrue();
        ops.Touches.Should().HaveCountGreaterThanOrEqualTo(2);
        ops.Touches[0].Phase.Should().Be(TouchPhase.Begin);
        ops.Touches[^1].Phase.Should().Be(TouchPhase.End);
    }

    [Fact]
    public async Task PassiveSteps_RunEvenWhileLocked()
    {
        var (e, ops, _) = Make();
        ops.Locked = () => true;
        var r = await Run(e, """{ "op": "wait", "ms": 100 }""");
        r.Success.Should().BeTrue();
    }

    [Fact]
    public async Task WaitUntil_StopsAtTargetMinusLead()
    {
        var (e, _, vt) = Make();
        vt.Now = DateTimeOffset.Parse("2026-12-12T19:59:50+07:00");
        var target = DateTimeOffset.Parse("2026-12-12T20:00:00+07:00") - TimeSpan.FromMilliseconds(100);

        var r = await Run(e, """{ "op": "wait_until", "time": "20:00:00", "leadMs": 100 }""");

        r.Success.Should().BeTrue();
        vt.Now.Should().BeOnOrAfter(target);
        vt.Now.Should().BeBefore(target + TimeSpan.FromMilliseconds(3));
    }

    [Fact]
    public async Task WaitUntil_TimePassedMoreThanTwoMinutes_Fails()
    {
        var (e, _, vt) = Make();
        vt.Now = DateTimeOffset.Parse("2026-12-12T20:10:00+07:00");
        var r = await Run(e, """{ "op": "wait_until", "time": "20:00:00" }""");
        r.Success.Should().BeFalse();
        r.Error.Should().Contain("đã qua");
    }

    [Fact]
    public async Task Resumed_AtNonIdempotentStep_RefusesToReplay()
    {
        var (e, ops, _) = Make();
        var r = await Run(e,
            """{ "op": "wait", "ms": 1 }, { "op": "tap_text", "text": "Mua ngay", "idempotent": false, "label": "place order" }""",
            startAt: 1, resumed: true);

        r.Success.Should().BeFalse();
        r.FailedStep.Should().Be(1);
        r.Error.Should().Contain("đặt hàng trùng");
        ops.Touches.Should().BeEmpty();
    }

    [Fact]
    public async Task Resumed_AtIdempotentStep_Continues()
    {
        var (e, ops, _) = Make();
        var r = await Run(e,
            """{ "op": "wait", "ms": 1 }, { "op": "tap_text", "text": "Mua ngay" }""", startAt: 1, resumed: true);
        r.Success.Should().BeTrue();
        ops.Touches.Should().HaveCountGreaterThanOrEqualTo(2);
        ops.Touches[0].Phase.Should().Be(TouchPhase.Begin);
        ops.Touches[^1].Phase.Should().Be(TouchPhase.End);
    }

    [Fact]
    public async Task Variables_AreSubstituted_UnknownVariableFails()
    {
        var (e, ops, _) = Make();
        var ok = await Run(e, """{ "op": "input_text", "text": "{{keyword}} - {{serial}}" }""",
            extra: """ "vars": { "keyword": "tai nghe" }, """);
        ok.Success.Should().BeTrue();
        ops.Texts.Should().ContainSingle().Which.Should().Be("tai nghe - SER-1");

        var bad = await Run(e, """{ "op": "input_text", "text": "{{nope}}" }""");
        bad.Success.Should().BeFalse();
        bad.Error.Should().Contain("nope");
    }

    [Fact]
    public async Task OptionalStep_FailureIsSkipped()
    {
        var (e, ops, _) = Make();
        var r = await Run(e, """
            { "op": "tap_text", "text": "Không có nút này", "timeoutMs": 500, "optional": true },
            { "op": "open_app", "package": "com.shopee.vn" }
            """);
        r.Success.Should().BeTrue();
        ops.Shell.Should().ContainSingle();
        ops.Touches.Should().BeEmpty();
    }

    [Fact]
    public async Task RequiredStep_Failure_ReportsStepIndexAndMessage()
    {
        var (e, _, _) = Make();
        var r = await Run(e, """{ "op": "wait", "ms": 1 }, { "op": "wait_text", "text": "Không bao giờ có", "timeoutMs": 600 }""");
        r.Success.Should().BeFalse();
        r.FailedStep.Should().Be(1);
        r.StepsCompleted.Should().Be(1);
        r.Error.Should().Contain("Không bao giờ có");
    }

    [Fact]
    public async Task TapRepeat_StopsAsSoonAsUntilTextAppears()
    {
        var (e, ops, _) = Make();
        const string without = "<hierarchy><node text='Mua ngay' bounds='[0,0][10,10]' /></hierarchy>";
        const string with    = "<hierarchy><node text='Đặt hàng' bounds='[0,0][10,10]' /></hierarchy>";
        ops.Dumps.Enqueue(without);
        ops.Dumps.Enqueue(with);

        var r = await Run(e, """{ "op": "tap_repeat", "x": 0.7, "y": 0.93, "intervalMs": 100, "maxMs": 30000, "untilText": "Đặt hàng" }""");

        r.Success.Should().BeTrue();
        int taps = ops.Touches.Count(t => t.Phase == TouchPhase.Begin);
        taps.Should().BeInRange(15, 40);     // ≈ 2 s of 100 ms taps, nowhere near the 30 s budget
    }

    [Fact]
    public async Task TapRepeat_TimesOut_WhenTextNeverAppears()
    {
        var (e, _, _) = Make();
        var r = await Run(e, """{ "op": "tap_repeat", "x": 0.5, "y": 0.5, "intervalMs": 100, "maxMs": 3000, "untilText": "Không bao giờ" }""");
        r.Success.Should().BeFalse();
        r.Error.Should().Contain("tap_repeat");
    }

    [Fact]
    public async Task StartAtStep_SkipsEarlierSteps_AndReportsProgress()
    {
        var (e, ops, _) = Make();
        var seen = new List<int>();
        var r = await Run(e,
            """{ "op": "open_app", "package": "a.b" }, { "op": "wait", "ms": 1 }, { "op": "wait", "ms": 1 }""",
            startAt: 1, onStep: seen.Add);

        r.Success.Should().BeTrue();
        ops.Shell.Should().BeEmpty();            // step 0 skipped
        seen.Should().Equal(1, 2, 3);            // 3 = Steps.Count (finished)
    }

    [Fact]
    public async Task Swipe_HumanizedPath_BeginsMovesAndEnds()
    {
        var (e, ops, _) = Make();
        var r = await Run(e, """{ "op": "swipe", "from": [0.5, 0.8], "to": [0.5, 0.3] }""");

        r.Success.Should().BeTrue();
        ops.Touches.First().Phase.Should().Be(TouchPhase.Begin);
        ops.Touches.Last().Phase.Should().Be(TouchPhase.End);
        ops.Touches.Count(t => t.Phase == TouchPhase.Move).Should().BeGreaterThan(5);
        ops.Touches.Should().OnlyContain(t => t.NormX >= 0 && t.NormX <= 1 && t.NormY >= 0 && t.NormY <= 1);
    }

    [Fact]
    public async Task Key_SendsDownThenUp()
    {
        var (e, ops, _) = Make();
        var r = await Run(e, """{ "op": "key", "code": 66 }""");
        r.Success.Should().BeTrue();
        ops.Keys.Select(k => k.Action).Should().Equal(KeyAction.Down, KeyAction.Up);
        ((int)ops.Keys[0].KeyCode).Should().Be(66);
    }

    [Fact]
    public async Task AssertText_And_AssertNoText()
    {
        var (e, _, _) = Make();
        (await Run(e, """{ "op": "assert_text", "text": "Giỏ hàng" }""")).Success.Should().BeTrue();
        (await Run(e, """{ "op": "assert_text", "text": "Không có" }""")).Success.Should().BeFalse();
        (await Run(e, """{ "op": "assert_no_text", "text": "Không có" }""")).Success.Should().BeTrue();
        (await Run(e, """{ "op": "assert_no_text", "text": "Mua ngay" }""")).Success.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidWorkflow_IsRejectedBeforeAnythingRuns()
    {
        var (e, ops, _) = Make();
        var r = await e.RunAsync("S", """{ "steps": [ { "op": "nope" } ] }""", 0, false, null, CancellationToken.None);
        r.Success.Should().BeFalse();
        ops.Shell.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var (e, _, _) = Make();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = () => e.RunAsync("S", """{ "steps": [ { "op": "wait", "ms": 10 } ] }""", 0, false, null, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ProductionStealth_BlocksUiDumpCalls()
    {
        var (e, _, _) = Make();
        var r = await Run(e, """{ "op": "assert_text", "text": "Giỏ hàng" }""",
            extra: """ "productionStealth": true, """);

        r.Success.Should().BeFalse();
        r.Error.Should().Contain("ProductionStealth").And.Contain("uiautomator");
    }

    [Fact]
    public async Task StealthWorkflowDeviceOps_RoutesUnicodeThroughClipboardPaste_NeverAdbShellInput()
    {
        var bridge = Substitute.For<IWorkflowTransportBridge>();
        bridge.SetClipboardAndPasteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        bridge.SendTextAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        bridge.InjectTouchAsync(Arg.Any<string>(), Arg.Any<HardwareTouch>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        var ops = new StealthWorkflowDeviceOps(new HumanizerEngine(seed: 12), bridge);

        await ops.InputTextAsync("SER-S1", "tai nghe không dây màu đen", CancellationToken.None);
        await bridge.Received(1).SetClipboardAndPasteAsync(
            "SER-S1", "tai nghe không dây màu đen", Arg.Is<ulong>(seq => seq > 0), Arg.Any<CancellationToken>());

        // Pure ASCII types cleanly via SendTextAsync without abusing clipboard paste
        await ops.InputTextAsync("SER-S1", "tai nghe bluetooth", CancellationToken.None);
        await bridge.Received(1).SendTextAsync("SER-S1", "tai nghe bluetooth", Arg.Any<CancellationToken>());
        await bridge.DidNotReceiveWithAnyArgs().ShellAsync(default!, default!, default);

        await ops.TapAsync("SER-S1", 540, 1200, 1080, 2340, CancellationToken.None);
        await bridge.Received(1).InjectTouchAsync("SER-S1", Arg.Is<HardwareTouch>(t => t.Phase == TouchPhase.Begin), Arg.Any<CancellationToken>());
        await bridge.Received(1).InjectTouchAsync("SER-S1", Arg.Is<HardwareTouch>(t => t.Phase == TouchPhase.Move), Arg.Any<CancellationToken>());
        await bridge.Received(1).InjectTouchAsync("SER-S1", Arg.Is<HardwareTouch>(t => t.Phase == TouchPhase.End), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TapRepeat_VariesTouchCoordinates_InsteadOfFixedCenterPixel()
    {
        var (e, ops, _) = Make();
        var r = await Run(e, """{ "op": "tap_repeat", "x": 0.7, "y": 0.93, "intervalMs": 90, "maxMs": 1200 }""");

        r.Success.Should().BeTrue();
        var begins = ops.Touches.Where(t => t.Phase == TouchPhase.Begin).ToList();
        begins.Count.Should().BeGreaterThanOrEqualTo(5);
        begins.Select(t => (t.NormX, t.NormY)).Distinct().Count().Should().BeGreaterThan(2,
            because: "tap_repeat must jitter coordinates naturally instead of clicking one identical pixel");
    }

    [Fact]
    public void ShopeeBuyTemplate_IsValid_AndEnforcesProductionStealth()
    {
        var (def, errors) = WorkflowParser.Parse(BoxPhone.Server.Api.WorkflowToolEndpoints.ShopeeBuyTemplate);
        errors.Should().BeEmpty();
        def.Should().NotBeNull();
        def!.ProductionStealth.Should().BeTrue();
        def.Steps.Should().NotContain(s => s.Op == WorkflowOps.TapText || s.Op == WorkflowOps.WaitText);
    }
}
