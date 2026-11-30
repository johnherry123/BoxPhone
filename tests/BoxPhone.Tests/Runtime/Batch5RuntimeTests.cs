using System.Diagnostics;
using BoxPhone.Runtime.CircuitBreaker;
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Runtime.Workflow;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Runtime;

public sealed class Batch5RuntimeTests
{
    [Fact]
    public void Humanizer_SwipeDecelPhase_DoesNotJumpBackwards()
    {
        var engine  = new HumanizerEngine(seed: 101);
        var profile = new SwipeProfile(
            MinStepCount: 30,
            MaxStepCount: 30,
            AccelPhaseFraction: 0.2f,
            DecelPhaseFraction: 0.4f);

        var seq = engine.SampleSwipeSequence(new PointF(0.5f, 0.90f), new PointF(0.5f, 0.10f), profile);
        seq.Count.Should().Be(32);

        // Moving upward (0.90 -> 0.10): Y must progress monotonically downward apart from tiny micro-tremor,
        // specifically it must NEVER bounce back near 0.90 in the decel zone [0.60..1.0].
        var moveYs = seq.Skip(1).SkipLast(1).Select(x => x.Touch.NormY).ToList();
        moveYs[0].Should().BeGreaterThan(0.80f);
        moveYs[^1].Should().BeLessThan(0.20f);

        int tailStart = (int)(moveYs.Count * 0.6);
        for (int i = tailStart; i < moveYs.Count; i++)
        {
            moveYs[i].Should().BeLessThan(0.50f, "deceleration tail must stay near target end, never snap backwards");
        }
    }

    [Fact]
    public void Humanizer_SessionCooldown_HasRealisticSecondsScale()
    {
        var engine = new HumanizerEngine(seed: 7);
        double totalMs = 0;
        const int n = 200;
        for (int i = 0; i < n; i++)
            totalMs += engine.SampleThinkTimeMs(WorkflowActionType.SessionCooldown).TotalMilliseconds;

        double meanMs = totalMs / n;
        meanMs.Should().BeGreaterThan(25_000.0, "Gamma(4, 15000) mean is ~60s, not ~3.3s");
    }

    [Theory]
    [InlineData(0.5f, 0.5f, -0.2f, -0.1f)]
    [InlineData(0.5f, 0.5f, 0f, 0f)]
    [InlineData(float.NaN, 0.5f, 0.1f, float.PositiveInfinity)]
    public void Humanizer_SampleTouchPoint_InvalidBboxDoesNotThrow(float x, float y, float w, float h)
    {
        var engine = new HumanizerEngine(seed: 1);
        var touch  = engine.SampleTouchPoint(new RectangleF(x, y, w, h));

        float.IsFinite(touch.NormX).Should().BeTrue();
        float.IsFinite(touch.NormY).Should().BeTrue();
    }

    [Fact]
    public async Task Humanizer_ConcurrentCalls_AreThreadSafe()
    {
        var engine = new HumanizerEngine(seed: 99);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                var t = engine.SampleTouchPoint(new RectangleF(0.2f, 0.2f, 0.6f, 0.6f));
                float.IsFinite(t.NormX).Should().BeTrue();
                var s = engine.SampleSwipeSequence(new PointF(0.5f, 0.8f), new PointF(0.5f, 0.2f), SwipeProfile.Default);
                s.Should().NotBeEmpty();
                engine.SampleThinkTimeMs(WorkflowActionType.TapButton).TotalMilliseconds.Should().BeGreaterThan(0);
            }
        }));

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task CircuitBreaker_HalfOpenFailure_ReopensCircuit()
    {
        var cb = new DeviceCircuitBreaker("CB-HALF", TestLoggerFactory.Create<DeviceCircuitBreaker>(), TimeSpan.FromMilliseconds(20));
        int tripEvents = 0;
        cb.OnTripped += (_, _) => Interlocked.Increment(ref tripEvents);

        cb.Trip("captcha");
        cb.State.Should().Be(CircuitBreakerState.Open);

        await Task.Delay(35);
        cb.CanExecute().Should().BeTrue();
        cb.State.Should().Be(CircuitBreakerState.HalfOpen);

        cb.RecordFailure("probe hit captcha again");
        cb.State.Should().Be(CircuitBreakerState.Open);
        cb.TripCount.Should().Be(2);
        tripEvents.Should().Be(2);
        cb.CanExecute().Should().BeFalse();
    }

    [Fact]
    public async Task Supervisor_TryGetAndSend_AreCaseInsensitive()
    {
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor("AbC-123", "M", "B", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            Substitute.For<IKillSwitch>());
        actor.Start();
        supervisor.Register(actor);

        supervisor.TryGet("abc-123", out var found).Should().BeTrue();
        found.Should().BeSameAs(actor);
        (await supervisor.SendAsync("ABC-123", new ActorMessage.StopWorkflow())).Should().BeTrue();
    }

    [Fact]
    public async Task DeviceActor_OfflineRejectsStartWorkflow_AndInternalRotationResumesRunningWorkflow()
    {
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
            .Returns(new IpRotationResult(true, "10.20.30.40", "1.1.1.1", "AS1", "VNPT", true, 35, "Asia/Ho_Chi_Minh"));

        var runner = new FakeHoldRunner();
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor("DA-1", "M", "B", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            proxy,
            killSwitch);
        actor.AttachWorkflowRunner(runner);
        actor.Start();

        // While Offline, StartWorkflow must NOT invoke runner
        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-off", "{ \"steps\": [ { \"op\": \"wait\", \"ms\": 10 } ] }"));
        await Task.Delay(80);
        runner.Calls.Should().Be(0);
        actor.State.Should().Be(DeviceLifecycleState.Offline);

        // Bootstrap -> StartWorkflow -> TriggerIpRotation pauses and resumes automatically
        actor.MarkBootstrapped();
        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-on", "{ \"steps\": [ { \"op\": \"wait\", \"ms\": 10 } ] }"));
        await Eventually(() => runner.Calls == 1 && actor.State == DeviceLifecycleState.RunningWorkflow);

        await actor.PostAsync(new ActorMessage.TriggerIpRotation());
        await Eventually(() => runner.Calls == 2 && actor.State == DeviceLifecycleState.RunningWorkflow);
        runner.LastResumed.Should().BeTrue();
    }

    [Fact]
    public async Task WorkflowEngine_KillSwitchLocked_FailsEvenOnOptionalStep()
    {
        var ops = new TestOps { Locked = () => true };
        var engine = new WorkflowEngine(ops, null, () => new HumanizerEngine(1),
            () => DateTimeOffset.UtcNow, (ts, _) => Task.CompletedTask);

        var r = await engine.RunAsync("S1",
            """{ "lockWaitMs": 0, "steps": [ { "op": "tap", "x": 0.5, "y": 0.5, "optional": true } ] }""",
            0, false, null, CancellationToken.None);

        r.Success.Should().BeFalse();
        r.Error.Should().Contain("Kill-Switch");
        ops.Touches.Should().BeEmpty();
    }

    [Fact]
    public async Task WorkflowEngine_And_StealthOps_ReleaseTouchAndKeyOnCancellation()
    {
        var ops = new TestOps();
        using var keyCts = new CancellationTokenSource();
        ops.OnInjectKey = k => { if (k.Action == KeyAction.Down) keyCts.Cancel(); };

        var engine = new WorkflowEngine(ops, null, () => new HumanizerEngine(1),
            () => DateTimeOffset.UtcNow, (ts, ct) => Task.Delay(ts, ct));

        await FluentActions.Awaiting(() => engine.RunAsync("S1",
            """{ "steps": [ { "op": "key", "code": 4 } ] }""",
            0, false, null, keyCts.Token)).Should().ThrowAsync<OperationCanceledException>();

        ops.Keys.Select(k => k.Action).Should().Equal(KeyAction.Down, KeyAction.Up);

        // Also test StealthWorkflowDeviceOps touch release on cancel mid-hold
        var bridge = Substitute.For<IWorkflowTransportBridge>();
        using var tapCts = new CancellationTokenSource();
        var recordedTouches = new List<HardwareTouch>();
        bridge.InjectTouchAsync(Arg.Any<string>(), Arg.Any<HardwareTouch>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var touch = ci.Arg<HardwareTouch>();
                recordedTouches.Add(touch);
                if (touch.Phase == TouchPhase.Begin) tapCts.Cancel();
                return ValueTask.CompletedTask;
            });

        var stealthOps = new StealthWorkflowDeviceOps(new HumanizerEngine(2), bridge);
        await FluentActions.Awaiting(() => stealthOps.TapAsync("S1", 500, 500, 1000, 2000, tapCts.Token))
            .Should().ThrowAsync<TaskCanceledException>();

        recordedTouches.Select(t => t.Phase).Should().Equal(TouchPhase.Begin, TouchPhase.End);
    }

    [Fact]
    public async Task WorkflowParser_And_Engine_RejectShellInjectionViaVariable()
    {
        const string wf = """
        {
          "vars": { "pkg": "com.shopee.vn; id" },
          "steps": [ { "op": "open_app", "package": "{{pkg}}" } ]
        }
        """;

        var (def, errors) = WorkflowParser.Parse(wf);
        errors.Should().BeEmpty();
        def.Should().NotBeNull();

        var ops    = new TestOps();
        var engine = new WorkflowEngine(ops);
        var res    = await engine.RunAsync("S1", wf, 0, false, null, CancellationToken.None);

        res.Success.Should().BeFalse();
        res.Error.Should().Contain("Package");
        ops.Shell.Should().BeEmpty();
    }

    [Fact]
    public void UiDump_HandlesLargeAreaWithoutOverflow_AndRejectsEmptyId()
    {
        var largeNode = new UiNode("Big", "", "com.app:id/ok", "Frame", true, 0, 0, 50_000, 50_000);
        largeNode.Area.Should().Be(2_500_000_000L);

        var nodes = new List<UiNode>
        {
            new("Button", "", "com.app:id/btn", "Button", true, 100, 100, 200, 200)
        };
        UiDump.Find(nodes, "id:", contains: false, 1080, 2220).Should().BeNull();
        UiDump.Find(nodes, "id:btn", contains: false, 1080, 2220).Should().NotBeNull();
    }

    [Fact]
    public void WorkflowTime_SubMillisecondTimeOfDay_UsesPassedGmt7Date()
    {
        var now = DateTimeOffset.Parse("2026-12-11T18:00:00Z"); // 2026-12-12 01:00 GMT+7
        WorkflowTime.TryParseGmt7("20:00:00.1234", now, out var parsed).Should().BeTrue();
        parsed.Offset.Should().Be(WorkflowTime.Gmt7);
        parsed.Year.Should().Be(2026);
        parsed.Month.Should().Be(12);
        parsed.Day.Should().Be(12);
        parsed.Hour.Should().Be(20);
    }

    private static async Task Eventually(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }

    private sealed class FakeHoldRunner : IWorkflowRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool LastResumed { get; private set; }

        public async Task<WorkflowRunResult> RunAsync(string serial, string workflowJson, int startAtStep, bool resumed,
            Action<int>? onStep, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            LastResumed = resumed;
            onStep?.Invoke(startAtStep);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return WorkflowRunResult.Ok(startAtStep);
        }
    }

    private sealed class TestOps : IWorkflowDeviceOps
    {
        public List<string> Shell { get; } = [];
        public List<HardwareTouch> Touches { get; } = [];
        public List<HardwareKey> Keys { get; } = [];
        public Func<bool> Locked { get; set; } = () => false;
        public Action<HardwareKey>? OnInjectKey { get; set; }

        public bool IsNetworkLocked(string serial) => Locked();
        public ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct) { Shell.Add(command); return ValueTask.FromResult(""); }
        public ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct) => ValueTask.FromResult("");
        public ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct) => ValueTask.FromResult((1080, 2220));
        public ValueTask InjectTouchAsync(string serial, HardwareTouch touch, CancellationToken ct) { Touches.Add(touch); return ValueTask.CompletedTask; }
        public ValueTask InjectKeyAsync(string serial, HardwareKey key, CancellationToken ct) { Keys.Add(key); OnInjectKey?.Invoke(key); return ValueTask.CompletedTask; }
        public ValueTask InputTextAsync(string serial, string text, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
