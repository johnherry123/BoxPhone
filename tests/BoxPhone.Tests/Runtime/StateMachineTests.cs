// ===========================================================================
// BoxPhone.Tests.Runtime — DeviceLifecycleStateMachine Tests
// ===========================================================================
using BoxPhone.Runtime.StateMachine;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Runtime;

using Trigger = DeviceLifecycleStateMachine.DeviceLifecycleTrigger;

public sealed class DeviceLifecycleStateMachineTests
{
    private readonly DeviceLifecycleStateMachine _sut;

    public DeviceLifecycleStateMachineTests()
    {
        _sut = new DeviceLifecycleStateMachine("TEST-001", TestLoggerFactory.Create<DeviceLifecycleStateMachine>());
    }

    // -----------------------------------------------------------------------
    // Initial state
    // -----------------------------------------------------------------------

    [Fact]
    public void InitialState_IsOffline()
    {
        _sut.State.Should().Be(DeviceLifecycleState.Offline);
    }

    // -----------------------------------------------------------------------
    // Happy path: Offline → Bootstrapping → Idle → Running → Idle
    // -----------------------------------------------------------------------

    [Fact]
    public void HappyPath_OfflineToIdleViaBootstrap()
    {
        _sut.Fire(Trigger.Connected);
        _sut.State.Should().Be(DeviceLifecycleState.Bootstrapping);

        _sut.Fire(Trigger.BootstrapCompleted);
        _sut.State.Should().Be(DeviceLifecycleState.Idle);
    }

    [Fact]
    public void HappyPath_IdleToRunningWorkflow()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.State.Should().Be(DeviceLifecycleState.RunningWorkflow);
    }

    [Fact]
    public void HappyPath_WorkflowCompleted_ReturnsToIdle()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.Fire(Trigger.WorkflowCompleted);
        _sut.State.Should().Be(DeviceLifecycleState.Idle);
    }

    [Fact]
    public void HappyPath_WorkflowStopped_ReturnsToIdle()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.Fire(Trigger.WorkflowStopped);
        _sut.State.Should().Be(DeviceLifecycleState.Idle);
    }

    // -----------------------------------------------------------------------
    // IP Rotation flow
    // -----------------------------------------------------------------------

    [Fact]
    public void IpRotation_FromIdle_TransitionsToWaiting()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.IpRotationTriggered);
        _sut.State.Should().Be(DeviceLifecycleState.WaitingForIpRotation);
    }

    [Fact]
    public void IpRotation_FromRunning_TransitionsToWaiting()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.Fire(Trigger.IpRotationTriggered);
        _sut.State.Should().Be(DeviceLifecycleState.WaitingForIpRotation);
    }

    [Fact]
    public void IpRotation_Completed_ReturnsToIdle()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.IpRotationTriggered);
        _sut.Fire(Trigger.IpRotationCompleted);
        _sut.State.Should().Be(DeviceLifecycleState.Idle);
    }

    [Fact]
    public void IpRotation_Failed_GoesToFaulted()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.IpRotationTriggered);
        _sut.Fire(Trigger.IpRotationFailed);
        _sut.State.Should().Be(DeviceLifecycleState.Faulted);
    }

    // -----------------------------------------------------------------------
    // Captcha detection
    // -----------------------------------------------------------------------

    [Fact]
    public void CaptchaDetected_FromRunning_TransitionsToCaptchaState()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.Fire(Trigger.CaptchaDetected);
        _sut.State.Should().Be(DeviceLifecycleState.CaptchaDetected);
    }

    [Fact]
    public void OperatorReset_FromCaptcha_ReturnsToIdle()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.Fire(Trigger.CaptchaDetected);
        _sut.Fire(Trigger.OperatorReset);
        _sut.State.Should().Be(DeviceLifecycleState.Idle);
    }

    [Fact]
    public void IpRotation_FromCaptcha_GoesToWaiting()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.Fire(Trigger.CaptchaDetected);
        _sut.Fire(Trigger.IpRotationTriggered);
        _sut.State.Should().Be(DeviceLifecycleState.WaitingForIpRotation);
    }

    // -----------------------------------------------------------------------
    // Fault handling
    // -----------------------------------------------------------------------

    [Fact]
    public void Fault_FromBootstrapping_GoesToFaulted()
    {
        _sut.Fire(Trigger.Connected);
        _sut.Fire(Trigger.FaultDetected);
        _sut.State.Should().Be(DeviceLifecycleState.Faulted);
    }

    [Fact]
    public void Fault_FromIdle_GoesToFaulted()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.FaultDetected);
        _sut.State.Should().Be(DeviceLifecycleState.Faulted);
    }

    [Fact]
    public void OperatorReset_FromFaulted_ReturnsToIdle()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.FaultDetected);
        _sut.Fire(Trigger.OperatorReset);
        _sut.State.Should().Be(DeviceLifecycleState.Idle);
    }

    [Fact]
    public void Restart_FromFaulted_GoesToBootstrapping()
    {
        BootstrapToIdle();
        _sut.Fire(Trigger.FaultDetected);
        _sut.Fire(Trigger.RestartRequested);
        _sut.State.Should().Be(DeviceLifecycleState.Bootstrapping);
    }

    // -----------------------------------------------------------------------
    // Invalid transitions (should not throw — Queued mode swallows)
    // -----------------------------------------------------------------------

    [Fact]
    public void InvalidTrigger_InOfflineState_DoesNotThrow()
    {
        // BootstrapCompleted in Offline state → invalid
        Action act = () => _sut.Fire(Trigger.BootstrapCompleted);
        act.Should().NotThrow("StateMachine with FiringMode.Queued should swallow invalid triggers");
    }

    [Fact]
    public void WorkflowStarted_InOffline_DoesNotChangeState()
    {
        _sut.Fire(Trigger.WorkflowStarted);
        _sut.State.Should().Be(DeviceLifecycleState.Offline,
            "invalid trigger should not change state");
    }

    // -----------------------------------------------------------------------
    // CanFire checks
    // -----------------------------------------------------------------------

    [Fact]
    public void CanFire_Connected_InOffline_IsTrue()
    {
        _sut.CanFire(Trigger.Connected).Should().BeTrue();
    }

    [Fact]
    public void CanFire_WorkflowStarted_InOffline_IsFalse()
    {
        _sut.CanFire(Trigger.WorkflowStarted).Should().BeFalse();
    }

    [Fact]
    public void CanFire_IpRotation_InIdle_IsTrue()
    {
        BootstrapToIdle();
        _sut.CanFire(Trigger.IpRotationTriggered).Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // Event notification
    // -----------------------------------------------------------------------

    [Fact]
    public void OnTransition_FiredOnEachStateChange()
    {
        var transitions = new List<DeviceLifecycleState>();
        _sut.OnTransition += (state, _) => transitions.Add(state);

        _sut.Fire(Trigger.Connected);
        _sut.Fire(Trigger.BootstrapCompleted);

        transitions.Should().HaveCount(2);
        transitions[0].Should().Be(DeviceLifecycleState.Bootstrapping);
        transitions[1].Should().Be(DeviceLifecycleState.Idle);
    }

    // -----------------------------------------------------------------------
    // Helper
    // -----------------------------------------------------------------------

    private void BootstrapToIdle()
    {
        _sut.Fire(Trigger.Connected);
        _sut.Fire(Trigger.BootstrapCompleted);
    }
}

