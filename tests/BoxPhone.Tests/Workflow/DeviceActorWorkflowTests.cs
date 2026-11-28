// ===========================================================================
// BoxPhone.Tests.Workflow — DeviceActor ⇄ WorkflowRunner integration
// ===========================================================================
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Workflow;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Workflow;

internal sealed class FakeRunner : IWorkflowRunner
{
    public sealed record Call(int StartAt, bool Resumed, string Json);

    public List<Call>                                    Calls   { get; } = [];
    public TaskCompletionSource<WorkflowRunResult>       Gate    { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool                                          WasCancelled { get; private set; }
    public int                                           ReportStep   { get; set; } = 3;

    public Task<WorkflowRunResult> RunAsync(string serial, string workflowJson, int startAtStep, bool resumed,
        Action<int>? onStep, CancellationToken ct)
    {
        Calls.Add(new Call(startAtStep, resumed, workflowJson));
        onStep?.Invoke(ReportStep);

        var gate = new TaskCompletionSource<WorkflowRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Gate = gate;
        ct.Register(() => { WasCancelled = true; gate.TrySetCanceled(ct); });
        return gate.Task;
    }
}

public sealed class DeviceActorWorkflowTests
{
    private static async Task Eventually(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }

    private static DeviceActor MakeActor(FakeRunner? runner, List<DeviceAlert>? alerts = null)
    {
        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor("WF-1", "Redmi", "Xiaomi", 1080, 2340, 10801),
            Substitute.For<IHardwareInputSink>(), Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(), Substitute.For<IKillSwitch>());

        if (alerts is not null)
            actor.OnAlert += a => { alerts.Add(a); return ValueTask.CompletedTask; };

        actor.AttachWorkflowRunner(runner);
        actor.Start();
        actor.MarkBootstrapped();
        return actor;
    }

    private const string Json = """{ "steps": [ { "op": "wait", "ms": 1 } ] }""";

    [Fact]
    public async Task StartWorkflow_RunsRunner_ThenReturnsToIdle()
    {
        var runner = new FakeRunner();
        await using var actor = MakeActor(runner);

        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-a", Json));
        await Eventually(() => actor.State == DeviceLifecycleState.RunningWorkflow && runner.Calls.Count == 1);
        runner.Calls[0].StartAt.Should().Be(0);
        runner.Calls[0].Resumed.Should().BeFalse();
        actor.GetSnapshot().WorkflowStepIndex.Should().Be(3);

        runner.Gate.SetResult(WorkflowRunResult.Ok(5));
        await Eventually(() => actor.State == DeviceLifecycleState.Idle);
    }

    [Fact]
    public async Task FailedWorkflow_RaisesManualInterventionAlert_AndGoesIdle()
    {
        var runner = new FakeRunner();
        var alerts = new List<DeviceAlert>();
        await using var actor = MakeActor(runner, alerts);

        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-b", Json));
        await Eventually(() => runner.Calls.Count == 1);

        runner.Gate.SetResult(WorkflowRunResult.Fail(2, "không thấy nút", 2));
        await Eventually(() => actor.State == DeviceLifecycleState.Idle);

        alerts.Should().ContainSingle(a => a.Type == AlertType.ManualInterventionRequired)
              .Which.Detail.Should().Contain("bước 2").And.Contain("không thấy nút");
    }

    [Fact]
    public async Task StopWorkflow_CancelsRunner()
    {
        var runner = new FakeRunner();
        await using var actor = MakeActor(runner);

        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-c", Json));
        await Eventually(() => runner.Calls.Count == 1);

        await actor.PostAsync(new ActorMessage.StopWorkflow());
        await Eventually(() => actor.State == DeviceLifecycleState.Idle);
        runner.WasCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task IpRotation_PausesRunner_AndResumesAtSameStep()
    {
        var runner = new FakeRunner { ReportStep = 4 };
        await using var actor = MakeActor(runner);

        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-d", Json));
        await Eventually(() => runner.Calls.Count == 1 && actor.GetSnapshot().WorkflowStepIndex == 4);

        await actor.PauseWorkflowAsync();
        runner.WasCancelled.Should().BeTrue();
        actor.State.Should().Be(DeviceLifecycleState.WaitingForIpRotation);

        actor.CompleteExternalIpRotation(true, "1.2.3.4", 40);

        await Eventually(() => runner.Calls.Count == 2);
        runner.Calls[1].StartAt.Should().Be(4);
        runner.Calls[1].Resumed.Should().BeTrue();
        runner.Calls[1].Json.Should().Be(Json);
        actor.State.Should().Be(DeviceLifecycleState.RunningWorkflow);
    }

    [Fact]
    public async Task NoRunnerAttached_KeepsLegacyBehaviour()
    {
        await using var actor = MakeActor(runner: null);
        await actor.PostAsync(new ActorMessage.StartWorkflow("wf-e", Json));
        await Eventually(() => actor.State == DeviceLifecycleState.RunningWorkflow);
    }
}
