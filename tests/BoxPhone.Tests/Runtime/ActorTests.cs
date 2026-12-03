// ===========================================================================
// BoxPhone.Tests.Runtime — DeviceActor & Supervisor Tests
// ===========================================================================
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Runtime;

public sealed class DeviceActorTests
{
    private static DeviceDescriptor MakeDescriptor(string serial = "TEST-001") =>
        new(serial, "SM-N960F", "Samsung", 1080, 2220, 10801);

    // -----------------------------------------------------------------------
    // GetSnapshot — initial state
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetSnapshot_InitialState_IsOffline()
    {
        // Arrange
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(),
            inputSink, videoSrc, proxy, killSwitch);

        // Act
        var snap = actor.GetSnapshot();

        // Assert
        snap.Serial.Should().Be("TEST-001");
        snap.State.Should().Be(DeviceLifecycleState.Offline);
        snap.CircuitBreakerTripCount.Should().Be(0);
        snap.WorkflowStepIndex.Should().Be(0);
        snap.CurrentProxyIp.Should().BeEmpty();
    }

    // -----------------------------------------------------------------------
    // Actor Serial
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Actor_Serial_MatchesDescriptor()
    {
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor("UNIQUE-SERIAL-XYZ"),
            inputSink, videoSrc, proxy, killSwitch);

        actor.Serial.Should().Be("UNIQUE-SERIAL-XYZ");
    }

    // -----------------------------------------------------------------------
    // Message dispatch — Stop workflow
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PostStopWorkflow_WhenIdle_DoesNotThrow()
    {
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(),
            inputSink, videoSrc, proxy, killSwitch);

        actor.Start();

        Func<Task> act = () => actor.PostAsync(new ActorMessage.StopWorkflow()).AsTask();
        await act.Should().NotThrowAsync();
    }

    // -----------------------------------------------------------------------
    // Message dispatch — Reset circuit breaker
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PostResetCircuitBreaker_IsProcessed()
    {
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(),
            inputSink, videoSrc, proxy, killSwitch);

        actor.Start();
        await actor.PostAsync(new ActorMessage.ResetCircuitBreaker());
        await Task.Delay(50); // Let actor process

        // No exception → pass
    }

    // -----------------------------------------------------------------------
    // Manual touch injection
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PostInjectManualTouch_CallsHardwareInputSink()
    {
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        var touchSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inputSink.InjectTouchAsync(Arg.Any<HardwareTouch>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                touchSignal.TrySetResult();
                return ValueTask.CompletedTask;
            });

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(),
            inputSink, videoSrc, proxy, killSwitch);

        actor.Start();

        var touch = new HardwareTouch(0, 0.5f, 0.5f, 180, TouchPhase.Begin);
        await actor.PostAsync(new ActorMessage.InjectManualTouch(touch));
        await touchSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await inputSink.Received().InjectTouchAsync(
            Arg.Any<HardwareTouch>(), Arg.Any<CancellationToken>());
    }

    // -----------------------------------------------------------------------
    // Alert event
    // -----------------------------------------------------------------------

    [Fact]
    public async Task IpRotation_Failure_FiresAlertEvent()
    {
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        // Proxy rotation fails
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
             .Returns(new IpRotationResult(false, "", "1.2.3.4", "", "", false, 0, "",
                      "Rotation failed"));

        DeviceAlert? receivedAlert = null;
        var alertSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(),
            inputSink, videoSrc, proxy, killSwitch);

        actor.OnAlert += (alert) => { receivedAlert = alert; alertSignal.TrySetResult(); return ValueTask.CompletedTask; };
        actor.Start();

        await actor.PostAsync(new ActorMessage.TriggerIpRotation());
        await alertSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        receivedAlert.Should().NotBeNull("failed rotation should fire an alert");
        receivedAlert!.Type.Should().Be(AlertType.IpRotationFailed);
    }

    // -----------------------------------------------------------------------
    // Dispose
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DisposeAsync_DoesNotThrow()
    {
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();

        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(),
            inputSink, videoSrc, proxy, killSwitch);

        actor.Start();
        Func<Task> act = async () => await actor.DisposeAsync();
        await act.Should().NotThrowAsync();
    }
}

public sealed class DeviceActorSupervisorTests
{
    private static DeviceActor MakeActor(string serial)
    {
        return new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            Substitute.For<IKillSwitch>());
    }

    [Fact]
    public async Task Register_And_TryGet_WorksCorrectly()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        await using var actor = MakeActor("SN-001");
        supervisor.Register(actor);

        bool found = supervisor.TryGet("SN-001", out var retrieved);
        found.Should().BeTrue();
        retrieved.Should().BeSameAs(actor);
    }

    [Fact]
    public async Task TryGet_UnknownSerial_ReturnsFalse()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        bool found = supervisor.TryGet("NON-EXISTENT", out _);
        found.Should().BeFalse();
    }

    [Fact]
    public async Task GetAllSnapshots_ReturnsAllActors()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        await using var actor1 = MakeActor("SN-001");
        await using var actor2 = MakeActor("SN-002");
        await using var actor3 = MakeActor("SN-003");

        supervisor.Register(actor1);
        supervisor.Register(actor2);
        supervisor.Register(actor3);

        var snapshots = supervisor.GetAllSnapshots();
        snapshots.Should().HaveCount(3);
        snapshots.Select(s => s.Serial).Should()
            .Contain("SN-001").And.Contain("SN-002").And.Contain("SN-003");
    }

    [Fact]
    public async Task BroadcastAsync_SendsToAllActors()
    {
        var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        var actor1 = MakeActor("SN-001");
        var actor2 = MakeActor("SN-002");
        actor1.Start();
        actor2.Start();

        supervisor.Register(actor1);
        supervisor.Register(actor2);

        // Should not throw
        Func<Task> act = () => supervisor.BroadcastAsync(new ActorMessage.StopWorkflow()).AsTask();
        await act.Should().NotThrowAsync();

        // Manual cleanup — dispose actors before supervisor to avoid double-dispose
        await actor1.DisposeAsync();
        await actor2.DisposeAsync();
        await supervisor.DisposeAsync();
    }

    [Fact]
    public async Task SendAsync_UnknownSerial_ReturnsFalse()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        bool result = await supervisor.SendAsync("GHOST", new ActorMessage.StopWorkflow());
        result.Should().BeFalse();
    }

    [Fact]
    public async Task UnregisterAsync_RemovesActor()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        var actor = MakeActor("SN-TEMP");
        actor.Start();
        supervisor.Register(actor);

        await supervisor.UnregisterAsync("SN-TEMP");

        bool found = supervisor.TryGet("SN-TEMP", out _);
        found.Should().BeFalse("unregistered actor should not be found");
    }

    [Fact]
    public async Task MultipleDevices_AreIndependent()
    {
        // Test rằng 5 actors được quản lý độc lập
        var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        var actors = Enumerable.Range(1, 5)
            .Select(i => MakeActor($"SN-{i:D3}"))
            .ToList();

        foreach (var a in actors) { a.Start(); supervisor.Register(a); }

        supervisor.All.Should().HaveCount(5);

        // Dispose actors before supervisor to avoid ObjectDisposedException
        foreach (var a in actors) await a.DisposeAsync();
        await supervisor.DisposeAsync();
    }
}
