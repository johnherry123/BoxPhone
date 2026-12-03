// ===========================================================================
// BoxPhone.Runtime.StateMachine — Device Lifecycle FSM (Stateless.NET)
// ===========================================================================
using Stateless;

namespace BoxPhone.Runtime.StateMachine;

/// <summary>
/// Finite State Machine cho vòng đời thiết bị.
/// Stateless.NET: thread-safe khi dùng FiringMode.Queued.
/// </summary>
public sealed class DeviceLifecycleStateMachine
{
    private readonly StateMachine<DeviceLifecycleState, DeviceLifecycleTrigger> _sm;
    private readonly ILogger                                                      _log;
    private readonly string                                                       _serial;
    private readonly Lock                                                         _smLock = new();

    // Triggers
    public enum DeviceLifecycleTrigger
    {
        Connected,
        BootstrapCompleted,
        WorkflowStarted,
        WorkflowCompleted,
        WorkflowStopped,
        IpRotationTriggered,
        IpRotationCompleted,
        IpRotationFailed,
        SessionResetStarted,
        SessionResetCompleted,
        SessionResetFailed,
        CaptchaDetected,
        OperatorReset,
        FaultDetected,
        ShutdownRequested,
        RestartRequested
    }

    public DeviceLifecycleState State
    {
        get { lock (_smLock) return _sm.State; }
    }

    // Events
    public event Action<DeviceLifecycleState, DeviceLifecycleTrigger>? OnTransition;

    public DeviceLifecycleStateMachine(string serial, ILogger log)
    {
        _serial = serial;
        _log    = log;

        _sm = new StateMachine<DeviceLifecycleState, DeviceLifecycleTrigger>(
                   DeviceLifecycleState.Offline,
                   FiringMode.Queued);  // Queued = thread-safe, không throw khi trigger bị chồng

        ConfigureTransitions();

        _sm.OnTransitioned(t =>
        {
            _log.LogInformation("[{S}] State: {From} → {To} (via {Trigger})",
                                 _serial, t.Source, t.Destination, t.Trigger);
            OnTransition?.Invoke(t.Destination, t.Trigger);
        });
    }

    private void ConfigureTransitions()
    {
        _sm.Configure(DeviceLifecycleState.Offline)
           .Permit(DeviceLifecycleTrigger.Connected,         DeviceLifecycleState.Bootstrapping)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested, DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.Bootstrapping)
           .Permit(DeviceLifecycleTrigger.BootstrapCompleted, DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.FaultDetected,      DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,  DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.WorkflowStarted,       DeviceLifecycleState.RunningWorkflow)
           .Permit(DeviceLifecycleTrigger.IpRotationTriggered,   DeviceLifecycleState.WaitingForIpRotation)
           .Permit(DeviceLifecycleTrigger.SessionResetStarted,   DeviceLifecycleState.ResettingSession)
           .Permit(DeviceLifecycleTrigger.CaptchaDetected,       DeviceLifecycleState.CaptchaDetected)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,      DeviceLifecycleState.ShuttingDown)
           .Permit(DeviceLifecycleTrigger.FaultDetected,          DeviceLifecycleState.Faulted);

        _sm.Configure(DeviceLifecycleState.Ready)
           .Permit(DeviceLifecycleTrigger.WorkflowStarted,       DeviceLifecycleState.RunningWorkflow)
           .Permit(DeviceLifecycleTrigger.IpRotationTriggered,   DeviceLifecycleState.WaitingForIpRotation)
           .Permit(DeviceLifecycleTrigger.SessionResetStarted,   DeviceLifecycleState.ResettingSession)
           .PermitReentry(DeviceLifecycleTrigger.SessionResetCompleted)
           .Permit(DeviceLifecycleTrigger.CaptchaDetected,       DeviceLifecycleState.CaptchaDetected)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,      DeviceLifecycleState.ShuttingDown)
           .Permit(DeviceLifecycleTrigger.FaultDetected,          DeviceLifecycleState.Faulted);

        _sm.Configure(DeviceLifecycleState.RunningWorkflow)
           .Permit(DeviceLifecycleTrigger.WorkflowCompleted,     DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.WorkflowStopped,       DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.IpRotationTriggered,   DeviceLifecycleState.WaitingForIpRotation)
           .Permit(DeviceLifecycleTrigger.SessionResetStarted,   DeviceLifecycleState.ResettingSession)
           .Permit(DeviceLifecycleTrigger.CaptchaDetected,       DeviceLifecycleState.CaptchaDetected)
           .Permit(DeviceLifecycleTrigger.FaultDetected,          DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,      DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.WaitingForIpRotation)
           .Permit(DeviceLifecycleTrigger.IpRotationCompleted,   DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.IpRotationFailed,      DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.FaultDetected,         DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.SessionResetStarted,   DeviceLifecycleState.ResettingSession)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,     DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.ResettingSession)
           .Permit(DeviceLifecycleTrigger.SessionResetCompleted, DeviceLifecycleState.Ready)
           .Permit(DeviceLifecycleTrigger.SessionResetFailed,    DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.FaultDetected,          DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,      DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.CaptchaDetected)
           .Ignore(DeviceLifecycleTrigger.CaptchaDetected)
           .Permit(DeviceLifecycleTrigger.OperatorReset,         DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.IpRotationTriggered,   DeviceLifecycleState.WaitingForIpRotation)
           .Permit(DeviceLifecycleTrigger.SessionResetStarted,   DeviceLifecycleState.ResettingSession)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,      DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.Faulted)
           .Permit(DeviceLifecycleTrigger.OperatorReset,         DeviceLifecycleState.Idle)
           .Permit(DeviceLifecycleTrigger.RestartRequested,       DeviceLifecycleState.Bootstrapping)
           .Permit(DeviceLifecycleTrigger.SessionResetStarted,   DeviceLifecycleState.ResettingSession)
           .Permit(DeviceLifecycleTrigger.ShutdownRequested,      DeviceLifecycleState.ShuttingDown);

        _sm.Configure(DeviceLifecycleState.ShuttingDown)
           .Permit(DeviceLifecycleTrigger.Connected,             DeviceLifecycleState.Offline);
    }

    public void Fire(DeviceLifecycleTrigger trigger)
    {
        lock (_smLock)
        {
            try { _sm.Fire(trigger); }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning("[{S}] Invalid FSM trigger {T} in state {S2}: {E}",
                                 _serial, trigger, _sm.State, ex.Message);
            }
        }
    }

    public bool CanFire(DeviceLifecycleTrigger trigger)
    {
        lock (_smLock) return _sm.CanFire(trigger);
    }
}

