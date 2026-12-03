// ===========================================================================
// BoxPhone.Runtime.Actors — Device Actor (Channel-based, isolated per device)
// ===========================================================================
using BoxPhone.Runtime.CircuitBreaker;
using BoxPhone.Runtime.StateMachine;
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Runtime.Workflow;
using System.Reactive.Subjects;

namespace BoxPhone.Runtime.Actors;

/// <summary>
/// Actor cô lập trạng thái cho 1 thiết bị vật lý.
/// Mỗi actor có Channel mailbox riêng — crash 1 actor không ảnh hưởng actor khác.
/// </summary>
public sealed class DeviceActor : IDeviceActor, IAsyncDisposable
{
    private readonly ILogger<DeviceActor>            _log;
    private readonly IHardwareInputSink              _inputSink;
    private readonly IVideoFrameSource               _videoSource;
    private readonly IUpstreamProxy                  _proxy;
    private readonly IKillSwitch                     _killSwitch;
    private readonly HumanizerEngine                 _humanizer;
    private readonly DeviceLifecycleStateMachine     _fsm;
    private readonly DeviceCircuitBreaker            _circuitBreaker;

    // Optional: IpAuditorService & IVisionEngine — null skips step (backward-compat with tests)
    private readonly IIpAuditor?                     _auditor;
    private readonly IVisionEngine?                  _visionEngine;

    private readonly Lock                              _stateLock = new();
    private readonly Channel<ActorMessage>           _mailbox;
    private readonly BehaviorSubject<DeviceLifecycleState> _stateSubject;
    private CancellationTokenSource?                 _cts;
    private Task?                                    _loopTask;
    private Task?                                    _visionTask;
    private long                                     _lastVisionCheckTicks;

    // Snapshot mutable state
    private string         _currentProxyIp     = string.Empty;
    private int            _currentLatencyMs   = 0;
    private string         _activeWorkflowId   = string.Empty;
    private string         _pausedWorkflowId   = string.Empty;
    private int            _workflowStepIndex  = 0;
    private DateTimeOffset _lastActivity       = DateTimeOffset.UtcNow;

    // Workflow execution (optional runner attached by DeviceFleetManager)
    private IWorkflowRunner?        _workflowRunner;
    private CancellationTokenSource? _wfCts;
    private string                  _activeWorkflowJson = string.Empty;
    private string                  _pausedWorkflowJson = string.Empty;
    private int                     _pausedStep         = 0;

    /// <summary>Attaches the engine that actually executes workflow steps for this phone.</summary>
    public void AttachWorkflowRunner(IWorkflowRunner? runner) => _workflowRunner = runner;

    // Events → Server layer subscribes
    public event Func<DeviceAlert, ValueTask>? OnAlert;

    public string               Serial       => Descriptor.Serial;
    public DeviceLifecycleState State        => _fsm.State;
    public bool                 IsCircuitBreakerOpen => _circuitBreaker.State == CircuitBreakerState.Open;
    public IObservable<DeviceLifecycleState> StateChanges => _stateSubject;

    public DeviceDescriptor Descriptor { get; }

    /// <summary>
    /// Primary constructor — 6 required params (compatible with existing tests).
    /// </summary>
    public DeviceActor(
        ILogger<DeviceActor>  log,
        DeviceDescriptor      descriptor,
        IHardwareInputSink    inputSink,
        IVideoFrameSource     videoSource,
        IUpstreamProxy        proxy,
        IKillSwitch           killSwitch)
        : this(log, descriptor, inputSink, videoSource, proxy, killSwitch, auditor: null, visionEngine: null)
    {
    }

    /// <summary>
    /// Extended constructor — 7 params including optional IIpAuditor.
    /// </summary>
    public DeviceActor(
        ILogger<DeviceActor>  log,
        DeviceDescriptor      descriptor,
        IHardwareInputSink    inputSink,
        IVideoFrameSource     videoSource,
        IUpstreamProxy        proxy,
        IKillSwitch           killSwitch,
        IIpAuditor?           auditor)
        : this(log, descriptor, inputSink, videoSource, proxy, killSwitch, auditor, visionEngine: null)
    {
    }

    /// <summary>
    /// Full constructor — includes optional IIpAuditor and IVisionEngine.
    /// </summary>
    public DeviceActor(
        ILogger<DeviceActor>  log,
        DeviceDescriptor      descriptor,
        IHardwareInputSink    inputSink,
        IVideoFrameSource     videoSource,
        IUpstreamProxy        proxy,
        IKillSwitch           killSwitch,
        IIpAuditor?           auditor,
        IVisionEngine?        visionEngine)
    {
        _log          = log;
        Descriptor    = descriptor;
        _inputSink    = inputSink;
        _videoSource  = videoSource;
        _proxy        = proxy;
        _killSwitch   = killSwitch;
        _auditor      = auditor;
        _visionEngine = visionEngine;
        _humanizer    = new HumanizerEngine();
        _fsm          = new DeviceLifecycleStateMachine(descriptor.Serial, log);
        _circuitBreaker = new DeviceCircuitBreaker(descriptor.Serial, log);

        _mailbox = Channel.CreateUnbounded<ActorMessage>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _stateSubject = new BehaviorSubject<DeviceLifecycleState>(DeviceLifecycleState.Offline);

        // Sync FSM state với BehaviorSubject
        _fsm.OnTransition += (state, _) =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try { _stateSubject.OnNext(state); }
                catch (ObjectDisposedException) { }
            }
        };

        // Circuit breaker trip → dừng runner + fire SignalR alert safely
        _circuitBreaker.OnTripped += (serial, reason) =>
        {
            lock (_stateLock)
            {
                CancelRunnerLocked();
                if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.CaptchaDetected))
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.CaptchaDetected);
                else if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.FaultDetected))
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.FaultDetected);
            }
            var handler = OnAlert;
            if (handler is not null)
            {
                var alert = new DeviceAlert(serial, AlertType.CircuitBreakerTripped,
                                            reason, null, DateTimeOffset.UtcNow);
                _ = Task.Run(async () =>
                {
                    try { await handler(alert); }
                    catch (Exception ex) { _log.LogWarning(ex, "[{S}] OnAlert handler failed.", Serial); }
                });
            }
        };
    }

    // -----------------------------------------------------------------------
    // Actor lifecycle
    // -----------------------------------------------------------------------

    public void Start(CancellationToken externalCt = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        CancellationToken ct = _cts.Token;
        _loopTask = Task.Run(() => MessageLoopAsync(ct), ct);
        if (_visionEngine is not null && _videoSource.NalUnits is not null)
            _visionTask = Task.Run(() => VisionLoopAsync(ct), ct);
        _log.LogInformation("[{S}] DeviceActor started.", Serial);
    }

    /// <summary>
    /// Transitions a newly bootstrapped physical device actor from Offline → Bootstrapping → Idle.
    /// </summary>
    public void MarkBootstrapped()
    {
        lock (_stateLock)
        {
            MarkBootstrappedLocked();
        }
    }

    private void MarkBootstrappedLocked()
    {
        if (_fsm.State == DeviceLifecycleState.Offline)
        {
            _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.Connected);
            _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.BootstrapCompleted);
        }
    }

    /// <summary>
    /// Pauses any active workflow and transitions the Actor into <see cref="DeviceLifecycleState.WaitingForIpRotation"/>
    /// before external IP rotation / force-stop begins.
    /// </summary>
    public ValueTask PauseWorkflowAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_stateLock)
        {
            PauseWorkflowForRotationLocked();
        }
        return ValueTask.CompletedTask;
    }

    private void PauseWorkflowForRotationLocked()
    {
        _pausedWorkflowId = _fsm.State == DeviceLifecycleState.RunningWorkflow
            ? _activeWorkflowId
            : string.Empty;

        if (!string.IsNullOrEmpty(_pausedWorkflowId))
        {
            // Remember where we were; the runner is cancelled and resumed after the new IP is verified.
            _pausedWorkflowJson = _activeWorkflowJson;
            _pausedStep         = _workflowStepIndex;
        }
        CancelRunnerLocked();

        if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationTriggered))
        {
            _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationTriggered);
        }

        _log.LogInformation("[{S}] Actor paused for IP rotation (state={State}, pausedWorkflow='{Wf}').",
            Serial, _fsm.State, _pausedWorkflowId);
    }

    /// <summary>
    /// Completes or fails an external IP rotation orchestrated by <c>PcUsbNetworkCoordinator</c>,
    /// restoring the Actor to <see cref="DeviceLifecycleState.Idle"/> (and resuming <see cref="DeviceLifecycleState.RunningWorkflow"/>
    /// if a workflow was paused) or transitioning to <see cref="DeviceLifecycleState.Faulted"/> on failure.
    /// </summary>
    public void CompleteExternalIpRotation(bool success, string newIp, int latencyMs)
    {
        lock (_stateLock)
        {
            if (success)
            {
                _currentProxyIp   = newIp ?? string.Empty;
                _currentLatencyMs = latencyMs;

                if (_fsm.State == DeviceLifecycleState.WaitingForIpRotation)
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationCompleted);

                if (!string.IsNullOrEmpty(_pausedWorkflowId) && _circuitBreaker.CanExecute())
                {
                    _activeWorkflowId = _pausedWorkflowId;
                    _pausedWorkflowId = string.Empty;
                    if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted))
                    {
                        _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted);
                        _activeWorkflowJson = _pausedWorkflowJson;
                        _pausedWorkflowJson = string.Empty;
                        StartRunnerLocked(_pausedStep, resumed: true);
                    }
                }
            }
            else
            {
                _currentProxyIp     = string.Empty;
                _currentLatencyMs   = 0;
                _pausedWorkflowId   = string.Empty;
                _pausedWorkflowJson = string.Empty;

                if (_fsm.State == DeviceLifecycleState.WaitingForIpRotation)
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationFailed);
            }
        }
    }

    /// <summary>
    /// Stops any active workflow and transitions the Actor into <see cref="DeviceLifecycleState.ResettingSession"/>
    /// at Step 1 of the 6-step session reset pipeline.
    /// </summary>
    public ValueTask BeginSessionResetAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_stateLock)
        {
            CancelRunnerLocked();
            _activeWorkflowId   = string.Empty;
            _pausedWorkflowId   = string.Empty;
            _activeWorkflowJson = string.Empty;
            _pausedWorkflowJson = string.Empty;
            _workflowStepIndex  = 0;

            if (_fsm.State == DeviceLifecycleState.Offline)
                MarkBootstrappedLocked();

            if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.SessionResetStarted))
                _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.SessionResetStarted);

            _log.LogInformation("[{S}] Session reset started (state={State}).", Serial, _fsm.State);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Finalizes the 6-step session reset pipeline: transitions to <see cref="DeviceLifecycleState.Ready"/>
    /// (<c>READY FOR NEXT SESSION</c>) on success, or <see cref="DeviceLifecycleState.Faulted"/> on any failure.
    /// </summary>
    public void CompleteSessionReset(bool success, string verifiedNewIp, int latencyMs)
    {
        if (success)
            _circuitBreaker.Reset();

        lock (_stateLock)
        {
            if (success)
            {
                _currentProxyIp   = verifiedNewIp ?? string.Empty;
                _currentLatencyMs = latencyMs;
                if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.SessionResetCompleted))
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.SessionResetCompleted);
            }
            else
            {
                _currentProxyIp   = string.Empty;
                _currentLatencyMs = 0;
                if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.SessionResetFailed))
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.SessionResetFailed);
                else if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.FaultDetected))
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.FaultDetected);
            }
        }
    }

    /// <summary>Trips the per-device circuit breaker immediately on critical security/root loss.</summary>
    public void TripCircuitBreaker(string reason) => _circuitBreaker.Trip(reason);

    /// <summary>Pins the active proxy lease during critical checkout actions.</summary>
    public IDisposable PinProxyForCriticalWorkflow() => _proxy.PinForCriticalWorkflow();

    public async ValueTask PostAsync(ActorMessage message, CancellationToken ct = default)
    {
        await _mailbox.Writer.WriteAsync(message, ct);
    }

    // -----------------------------------------------------------------------
    // Message Loop (runs in its own Task, never blocks thread pool)
    // -----------------------------------------------------------------------

    private async Task MessageLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var msg in _mailbox.Reader.ReadAllAsync(ct))
            {
                _lastActivity = DateTimeOffset.UtcNow;
                try
                {
                    await DispatchAsync(msg, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _log.LogError(ex, "[{S}] Actor message dispatch error: {T}", Serial, msg.GetType().Name);
                    CancelRunner();
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.FaultDetected);
                    await FireAlertAsync(AlertType.TransportFaulted, ex.Message, null, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "[{S}] Actor message loop crashed.", Serial);
        }
        finally
        {
            _stateSubject.OnCompleted();
        }
    }

    private async ValueTask DispatchAsync(ActorMessage msg, CancellationToken ct)
    {
        switch (msg)
        {
            case ActorMessage.InjectManualTouch touch:
                await HandleManualTouchAsync(touch, ct);
                break;

            case ActorMessage.InjectManualKey key:
                await HandleManualKeyAsync(key, ct);
                break;

            case ActorMessage.TriggerIpRotation:
                await HandleIpRotationAsync(ct);
                break;

            case ActorMessage.ResetCircuitBreaker:
                _circuitBreaker.Reset();
                lock (_stateLock)
                {
                    if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.OperatorReset))
                        _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.OperatorReset);
                }
                break;

            case ActorMessage.StartWorkflow wf:
                await HandleStartWorkflowAsync(wf, ct);
                break;

            case ActorMessage.StopWorkflow:
                lock (_stateLock)
                {
                    CancelRunnerLocked();
                    _activeWorkflowId   = string.Empty;
                    _activeWorkflowJson = string.Empty;
                    _pausedWorkflowId   = string.Empty;
                    _pausedWorkflowJson = string.Empty;
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStopped);
                }
                break;

            case ActorMessage.WorkflowFinished finished:
                await HandleWorkflowFinishedAsync(finished, ct);
                break;

            case ActorMessage.Shutdown:
                lock (_stateLock)
                {
                    CancelRunnerLocked();
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.ShutdownRequested);
                }
                if (_cts is not null) await _cts.CancelAsync();
                break;
        }
    }

    // -----------------------------------------------------------------------
    // Manual input (người thật điều khiển qua WebUI)
    // -----------------------------------------------------------------------

    private async ValueTask HandleManualTouchAsync(ActorMessage.InjectManualTouch msg, CancellationToken ct)
    {
        // Apply subtle biological micro-jitter (±0.15% screen) while preserving real-time
        // TouchPhase (Begin / Move / End) so live WebUI taps, drags, and swipes work at 60 FPS.
        float minX = Math.Clamp(msg.Touch.NormX - 0.0015f, 0f, 1f);
        float minY = Math.Clamp(msg.Touch.NormY - 0.0015f, 0f, 1f);
        var   bbox = new RectangleF(minX, minY, 0.003f, 0.003f);

        var sampled = _humanizer.SampleTouchPoint(bbox, msg.Touch.SlotId);
        var touch   = sampled with
        {
            NormX = Math.Clamp(sampled.NormX, 0f, 1f),
            NormY = Math.Clamp(sampled.NormY, 0f, 1f),
            Phase = msg.Touch.Phase
        };

        await _inputSink.InjectTouchAsync(touch, ct);
    }

    private ValueTask HandleManualKeyAsync(ActorMessage.InjectManualKey msg, CancellationToken ct)
        => _inputSink.InjectKeyAsync(msg.Key, ct);

    // -----------------------------------------------------------------------
    // IP Rotation — Full deterministic 7-step sequence (Luồng 2)
    // -----------------------------------------------------------------------

    private async ValueTask HandleIpRotationAsync(CancellationToken ct)
    {
        string oldIp;
        lock (_stateLock)
        {
            oldIp = _currentProxyIp;
            PauseWorkflowForRotationLocked();
        }

        // ── Step 1: Engage Kill-Switch immediately (blocks all new connections) ──
        _killSwitch.Engage(Serial, KillReason.IpRotationInProgress);
        _log.LogInformation("[{S}] Kill-switch ENGAGED for IP rotation (old IP: {OldIp}).", Serial, oldIp);

        try
        {
            // ── Step 2: Rotate IP via proxy provider ──
            IpRotationResult result = await _proxy.RotateIpAsync(ct);

            if (!result.Success)
            {
                _log.LogError("[{S}] IP rotation failed: {R}", Serial, result.FailureReason);
                FailIpRotationLocked();
                await FireAlertAsync(AlertType.IpRotationFailed, result.FailureReason ?? "Unknown", null, ct);
                // Kill-switch stays ACTIVE on failure — intentional, safe default.
                return;
            }

            string verifiedIp;
            int    verifiedLatencyMs;

            // ── Step 3: IP Audit (optional — skipped if no auditor injected) ──
            if (_auditor is not null)
            {
                string deviceTimezone = GetDeviceTimezone();
                IpAuditOutcome outcome = await _auditor.VerifyWithRetryAsync(
                    _proxy, oldIp, deviceTimezone, ct: ct);

                if (!outcome.ShouldRelease)
                {
                    _log.LogError(
                        "[{S}] IP audit FAILED after {N} attempts — kill-switch remains ACTIVE.",
                        Serial, outcome.AttemptsTaken);
                    FailIpRotationLocked();
                    await FireAlertAsync(AlertType.IpRotationFailed,
                        $"Audit failed: hosting/ASN/timezone check rejected after {outcome.AttemptsTaken} attempts.",
                        null, ct);
                    return;
                }

                _log.LogInformation(
                    "[{S}] IP audit PASSED ({N} attempts) — new IP: {NewIp}.",
                    Serial, outcome.AttemptsTaken, outcome.FinalResult.NewIp);

                // ── Step 4: Release Kill-Switch only after audit passes ──
                _killSwitch.Release(Serial);
                verifiedIp        = outcome.FinalResult.NewIp;
                verifiedLatencyMs = outcome.FinalResult.LatencyMs;
            }
            else
            {
                // No auditor — release immediately after successful RotateIpAsync
                _killSwitch.Release(Serial);
                verifiedIp        = result.NewIp;
                verifiedLatencyMs = result.LatencyMs;
            }

            lock (_stateLock)
            {
                _currentProxyIp   = verifiedIp;
                _currentLatencyMs = verifiedLatencyMs;

                _log.LogInformation("[{S}] Kill-switch RELEASED. IP: {Old} → {New} ({LatMs}ms).",
                    Serial, oldIp, _currentProxyIp, _currentLatencyMs);

                if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationCompleted))
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationCompleted);

                if (!string.IsNullOrEmpty(_pausedWorkflowId) &&
                    _circuitBreaker.CanExecute() &&
                    _fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted))
                {
                    _activeWorkflowId   = _pausedWorkflowId;
                    _pausedWorkflowId   = string.Empty;
                    _activeWorkflowJson = _pausedWorkflowJson;
                    _pausedWorkflowJson = string.Empty;
                    _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted);
                    StartRunnerLocked(_pausedStep, resumed: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _log.LogWarning("[{S}] IP rotation cancelled — kill-switch remains ACTIVE.", Serial);
            FailIpRotationLocked();
            // Do NOT release kill-switch on cancel.
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[{S}] IP rotation exception — kill-switch remains ACTIVE.", Serial);
            FailIpRotationLocked();
            await FireAlertAsync(AlertType.IpRotationFailed, ex.Message, null, ct);
            // Kill-switch stays ACTIVE on any exception — safe default.
        }
    }

    private void FailIpRotationLocked()
    {
        lock (_stateLock)
        {
            _pausedWorkflowId   = string.Empty;
            _pausedWorkflowJson = string.Empty;
            if (_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationFailed))
                _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.IpRotationFailed);
        }
    }

    /// <summary>
    /// Returns the device's declared timezone string (e.g. "Asia/Ho_Chi_Minh").
    /// DeviceDescriptor does not carry timezone — it must be read via shell
    /// (setprop persist.sys.timezone) or tracked from the last IpAuditOutcome.
    /// Return empty to skip timezone validation in IpAuditorService.
    /// </summary>
    private static string GetDeviceTimezone() => string.Empty;

    // -----------------------------------------------------------------------
    // Workflow
    // -----------------------------------------------------------------------

    private ValueTask HandleStartWorkflowAsync(ActorMessage.StartWorkflow msg, CancellationToken ct)
    {
        if (!_circuitBreaker.CanExecute())
        {
            _log.LogWarning("[{S}] Cannot start workflow — circuit breaker is Open.", Serial);
            return ValueTask.CompletedTask;
        }

        lock (_stateLock)
        {
            if (!_fsm.CanFire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted))
            {
                _log.LogWarning("[{S}] Cannot start workflow '{W}' in state {State}.", Serial, msg.WorkflowId, _fsm.State);
                return ValueTask.CompletedTask;
            }

            _activeWorkflowId   = msg.WorkflowId;
            _activeWorkflowJson = msg.WorkflowJson;
            _workflowStepIndex  = 0;
            _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStarted);

            _log.LogInformation("[{S}] Workflow '{W}' started.", Serial, msg.WorkflowId);
            if (_workflowRunner is null)
                _log.LogWarning("[{S}] No workflow runner attached — workflow '{W}' is only marked as running.", Serial, msg.WorkflowId);
            else
                StartRunnerLocked(0, resumed: false);
        }
        return ValueTask.CompletedTask;
    }

    private void StartRunnerLocked(int startAt, bool resumed)
    {
        var runner = _workflowRunner;
        if (runner is null) return;

        CancelRunnerLocked();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts?.Token ?? CancellationToken.None);
        _wfCts = cts;
        string json = _activeWorkflowJson;
        string id   = _activeWorkflowId;

        _ = Task.Run(async () =>
        {
            using (cts)
            {
                WorkflowRunResult res;
                try
                {
                    res = await runner.RunAsync(Serial, json, startAt, resumed, i => Volatile.Write(ref _workflowStepIndex, i), cts.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    res = WorkflowRunResult.Fail(Volatile.Read(ref _workflowStepIndex), ex.Message, Volatile.Read(ref _workflowStepIndex));
                }

                if (cts.IsCancellationRequested) return;   // paused / stopped / replaced — the new owner decides
                try { await PostAsync(new ActorMessage.WorkflowFinished(id, res.Success, res.Error, res.FailedStep)); }
                catch { /* mailbox closed */ }
            }
        }, CancellationToken.None);
    }

    private void CancelRunner()
    {
        lock (_stateLock)
            CancelRunnerLocked();
    }

    private void CancelRunnerLocked()
    {
        var c = Interlocked.Exchange(ref _wfCts, null);
        if (c is null) return;
        try { c.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async ValueTask HandleWorkflowFinishedAsync(ActorMessage.WorkflowFinished msg, CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (msg.WorkflowId != _activeWorkflowId || _fsm.State != DeviceLifecycleState.RunningWorkflow)
                return; // stale result of a run that was replaced / stopped

            _activeWorkflowId   = string.Empty;
            _activeWorkflowJson = string.Empty;
            _fsm.Fire(DeviceLifecycleStateMachine.DeviceLifecycleTrigger.WorkflowStopped);
        }

        if (msg.Success)
        {
            _circuitBreaker.RecordSuccess();
            _log.LogInformation("[{S}] Workflow '{W}' finished OK.", Serial, msg.WorkflowId);
            return;
        }

        if (_circuitBreaker.State == CircuitBreakerState.HalfOpen)
            _circuitBreaker.RecordFailure(msg.Error);

        _log.LogWarning("[{S}] Workflow '{W}' stopped at step {I}: {E}", Serial, msg.WorkflowId, msg.FailedStep, msg.Error);
        await FireAlertAsync(AlertType.ManualInterventionRequired,
            $"Kịch bản '{msg.WorkflowId}' dừng ở bước {msg.FailedStep}: {msg.Error}", null, ct);
    }

    // -----------------------------------------------------------------------
    // Vision AI / Captcha & Shopee Error Code (F00 / F01 / etc.) inspection
    // -----------------------------------------------------------------------

    /// <summary>
    /// Evaluates a decoded/thumbnail frame against <see cref="IVisionEngine"/> and trips the
    /// per-device circuit breaker + alert pipeline if a CAPTCHA or error code (F00/F01/etc.) appears.
    /// </summary>
    public async ValueTask<AppErrorCode> EvaluateFrameWithVisionAsync(H264NalUnit frame, CancellationToken ct = default)
    {
        if (_visionEngine is null) return AppErrorCode.None;

        try
        {
            AppErrorCode detectedCode = _visionEngine.DetectErrorCode(frame);
            if (detectedCode is not AppErrorCode.None and not AppErrorCode.Unknown)
            {
                if (_circuitBreaker.State != CircuitBreakerState.Open)
                {
                    string reason = $"Vision detected Shopee/app error code {detectedCode}";
                    _circuitBreaker.Trip(reason);
                    await FireAlertAsync(AlertType.ErrorCodeFound, detectedCode.ToString(), null, ct);
                }
                return detectedCode;
            }

            if (_visionEngine.IsCaptchaFrame(frame) || detectedCode == AppErrorCode.Unknown)
            {
                if (_circuitBreaker.State != CircuitBreakerState.Open)
                {
                    string reason = detectedCode == AppErrorCode.Unknown
                        ? "Vision detected CAPTCHA / verification challenge"
                        : "Vision detected CAPTCHA frame";
                    _circuitBreaker.Trip(reason);
                    await FireAlertAsync(AlertType.CaptchaDetected, reason, null, ct);
                }
                return detectedCode == AppErrorCode.None ? AppErrorCode.Unknown : detectedCode;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Vision frame inspection error.", Serial);
        }

        return AppErrorCode.None;
    }

    private async Task VisionLoopAsync(CancellationToken ct)
    {
        try
        {
            var reader = _videoSource.NalUnits;
            if (reader is null) return;

            await foreach (var nal in reader.ReadAllAsync(ct))
            {
                long nowTicks = Environment.TickCount64;
                long prevTicks = Interlocked.Read(ref _lastVisionCheckTicks);
                if (!nal.IsKeyFrame && nowTicks - prevTicks < 1_000)
                    continue;
                if (nowTicks - prevTicks < 500)
                    continue;

                Interlocked.Exchange(ref _lastVisionCheckTicks, nowTicks);
                await EvaluateFrameWithVisionAsync(nal, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Vision loop exited.", Serial);
        }
    }

    // -----------------------------------------------------------------------
    // Alert helper
    // -----------------------------------------------------------------------

    private async ValueTask FireAlertAsync(AlertType type, string detail, byte[]? frame, CancellationToken ct)
    {
        var alert = new DeviceAlert(Serial, type, detail, frame, DateTimeOffset.UtcNow);
        if (OnAlert is not null)
            await OnAlert(alert);
    }

    // -----------------------------------------------------------------------
    // Snapshot
    // -----------------------------------------------------------------------

    /// <summary>
    /// Updates live verified IP &amp; latency shown in telemetry snapshots.
    /// </summary>
    public void UpdateNetworkTelemetry(string ip, int latencyMs)
    {
        lock (_stateLock)
        {
            _currentProxyIp   = ip ?? string.Empty;
            _currentLatencyMs = latencyMs;
        }
    }

    public DeviceActorSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return new DeviceActorSnapshot(
                Serial:                  Serial,
                State:                   _fsm.State,
                CurrentProxyIp:          _currentProxyIp,
                CurrentProxyLatencyMs:   _currentLatencyMs,
                ActiveWorkflowId:        _activeWorkflowId,
                WorkflowStepIndex:       Volatile.Read(ref _workflowStepIndex),
                LastActivityUtc:         _lastActivity,
                CircuitBreakerTripCount: _circuitBreaker.TripCount
            );
        }
    }

    private int _disposed; // 0 = not disposed, 1 = disposed (atomic flag for idempotency)

    public async ValueTask DisposeAsync()
    {
        // Guard against double-dispose (supervisor + manual disposal in tests)
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        _mailbox.Writer.TryComplete();
        CancelRunner();
        if (_cts is not null)
            await _cts.CancelAsync();

        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* expected if cancelled before loop scheduled */ }
        }
        if (_visionTask is not null)
        {
            try { await _visionTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* expected on shutdown */ }
        }

        _cts?.Dispose();
        _stateSubject.Dispose();
    }
}
