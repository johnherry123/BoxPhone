// ===========================================================================
// BoxPhone.Android — DeviceTransportImpl
// Full IDeviceTransport implementation for one physical Android device.
//
// State machine (Stateless library):
//   Disconnected ──ConnectAsync──▶ Connecting
//   Connecting ──ADB ok──▶ AdbHandshaked
//   AdbHandshaked ──reverse port──▶ ReversePortEstablished
//   ReversePortEstablished ──scrcpy──▶ ScrcpyRunning
//   ScrcpyRunning ──read loop──▶ Ready
//   any state ──error──▶ Faulted
//   any state ──DisconnectAsync──▶ Disconnected
//
// Design constraints:
//   • NEVER forks adb.exe
//   • NEVER calls adb shell input
//   • DisconnectAsync is idempotent and safe to call from Faulted
// ===========================================================================
using System.Reactive.Subjects;
using BoxPhone.Android.Adb;
using BoxPhone.Android.Bootstrapping;
using BoxPhone.Android.Port;
using BoxPhone.Android.Scrcpy;
using Stateless;

namespace BoxPhone.Android;

/// <summary>
/// Coordinates ADB + scrcpy lifecycle for one physical device.
/// Exposes <see cref="IDeviceTransport"/> contract to the Runtime layer.
/// </summary>
public sealed class DeviceTransportImpl : IDeviceTransport
{
    private readonly ILogger<DeviceTransportImpl> _log;
    private readonly AdbSmartSocketClient         _adb;
    private readonly ReversePortManager           _portMgr;
    private readonly byte[]                       _serverJar;
    private readonly Func<string?, string?, UhidHardwareProfile> _uhidResolver;
    private UhidHardwareProfile                  _resolvedUhidProfile;

    private ScrcpyServerManager?               _scrcpy;
    private CancellationTokenSource?           _readCts;
    private Task?                              _readLoopTask;
    private int                               _disposed; // 0 = alive, 1 = disposed

    private readonly BehaviorSubject<TransportState> _stateSubject =
        new(TransportState.Disconnected);

    // Stateless FSM for deterministic transition enforcement
    private readonly StateMachine<TransportState, TransportTrigger> _fsm;

    public DeviceDescriptor Descriptor  { get; }
    public TransportState   State       => _stateSubject.Value;
    public IObservable<TransportState>  StateChanges => _stateSubject;

    // Expose sub-sockets for the Runtime layer
    public ScrcpyVideoSocket?   VideoSocket   => _scrcpy?.VideoSocket;
    public ScrcpyControlSocket? ControlSocket => _scrcpy?.ControlSocket;

    /// <summary>Fired when scrcpy-server is automatically restarted after an unexpected video stream exit.</summary>
    public event Action<ScrcpyVideoSocket, ScrcpyControlSocket>? OnScrcpyReconnected;

    public DeviceTransportImpl(
        ILogger<DeviceTransportImpl> log,
        AdbSmartSocketClient         adb,
        ReversePortManager           portMgr,
        DeviceDescriptor             descriptor,
        byte[]                       serverJar,
        Func<string?, string?, UhidHardwareProfile>? uhidResolver = null)
    {
        _log          = log;
        _adb          = adb;
        _portMgr      = portMgr;
        Descriptor    = descriptor;
        _serverJar    = serverJar;
        _uhidResolver = uhidResolver ?? ((m, mfg) => UhidHardwareProfile.Resolve(m, mfg));
        _resolvedUhidProfile = _uhidResolver(descriptor.Model, descriptor.Manufacturer);

        // ── Build state machine ────────────────────────────────────────────
        _fsm = new StateMachine<TransportState, TransportTrigger>(
            () => _stateSubject.Value,
            s  => _stateSubject.OnNext(s));

        _fsm.Configure(TransportState.Disconnected)
            .Permit(TransportTrigger.Connect,          TransportState.Connecting);

        _fsm.Configure(TransportState.Connecting)
            .Permit(TransportTrigger.AdbOk,            TransportState.AdbHandshaked)
            .Permit(TransportTrigger.Fault,            TransportState.Faulted);

        _fsm.Configure(TransportState.AdbHandshaked)
            .Permit(TransportTrigger.ReversePortOk,    TransportState.ReversePortEstablished)
            .Permit(TransportTrigger.Fault,            TransportState.Faulted);

        _fsm.Configure(TransportState.ReversePortEstablished)
            .Permit(TransportTrigger.ScrcpyOk,         TransportState.ScrcpyRunning)
            .Permit(TransportTrigger.Fault,            TransportState.Faulted);

        _fsm.Configure(TransportState.ScrcpyRunning)
            .Permit(TransportTrigger.ReadLoopStarted,  TransportState.Ready)
            .Permit(TransportTrigger.Fault,            TransportState.Faulted);

        _fsm.Configure(TransportState.Ready)
            .Permit(TransportTrigger.Disconnect,       TransportState.Disconnected)
            .Permit(TransportTrigger.Fault,            TransportState.Faulted);

        _fsm.Configure(TransportState.Faulted)
            .Permit(TransportTrigger.Disconnect,       TransportState.Disconnected);
    }

    // -------------------------------------------------------------------------
    // IDeviceTransport
    // -------------------------------------------------------------------------

    public async ValueTask ConnectAsync(CancellationToken ct = default)
    {
        _fsm.Fire(TransportTrigger.Connect);
        _log.LogInformation("[{S}] Transport connect sequence starting...", Descriptor.Serial);

        try
        {
            // ── 1. ADB handshake (implicit: any ADB command proves daemon is alive) ──
            (int w, int h, string model, string ver) =
                await _adb.GetDeviceInfoAsync(Descriptor.Serial, ct);

            _log.LogInformation("[{S}] ADB ok: {Model} Android {Ver}, screen {W}×{H}",
                                Descriptor.Serial, model, ver, w, h);
            _fsm.Fire(TransportTrigger.AdbOk);

            // ── 2. Reverse port ───────────────────────────────────────────────
            int pcPort = await _portMgr.AllocateAndSetupAsync(Descriptor.Serial, ct);
            _log.LogInformation("[{S}] Reverse port: phone:{Phone}→PC:{Pc}",
                                Descriptor.Serial, 10800, pcPort);
            _fsm.Fire(TransportTrigger.ReversePortOk);

            // ── 3. scrcpy-server launch & connect ─────────────────────────────
            int screenW = w > 0 ? w : Descriptor.ScreenWidth;
            int screenH = h > 0 ? h : Descriptor.ScreenHeight;
            string effectiveModel = !string.IsNullOrWhiteSpace(model) ? model : Descriptor.Model;
            _resolvedUhidProfile = _uhidResolver(effectiveModel, Descriptor.Manufacturer);

            _scrcpy = new ScrcpyServerManager(
                _log.As<ScrcpyServerManager>(),
                _adb,
                Descriptor.Serial,
                screenW, screenH,
                _resolvedUhidProfile);

            await _scrcpy.StartAsync(_serverJar, ct);
            _fsm.Fire(TransportTrigger.ScrcpyOk);

            // ── 4. Start video read loop with automatic self-healing ──────────
            // Lifetime CTS independent of caller's initial connect timeout token
            _readCts = new CancellationTokenSource();
            var readTok = _readCts.Token;
            _readLoopTask = Task.Run(
                () => RunVideoAndAutoHealLoopAsync(screenW, screenH, readTok),
                CancellationToken.None);

            _fsm.Fire(TransportTrigger.ReadLoopStarted);
            _log.LogInformation("[{S}] Transport READY.", Descriptor.Serial);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[{S}] Transport connect failed — cleaning up partial resources.", Descriptor.Serial);
            SafeFire(TransportTrigger.Fault);
            if (_scrcpy is not null)
            {
                try { await _scrcpy.DisposeAsync(); } catch { }
                _scrcpy = null;
            }
            try { await _portMgr.ReleaseAsync(Descriptor.Serial, CancellationToken.None); } catch { }
            throw;
        }
    }

    public async ValueTask DisconnectAsync(CancellationToken ct = default)
    {
        SafeFire(TransportTrigger.Disconnect);
        _log.LogInformation("[{S}] Disconnecting transport...", Descriptor.Serial);

        // Cancel read loop first
        if (_readCts is not null)
        {
            await _readCts.CancelAsync();
            if (_readLoopTask is not null)
            {
                try { await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(2), ct); }
                catch { /* timeout or cancelled — expected */ }
            }
            _readCts.Dispose();
            _readCts = null;
        }

        // Teardown scrcpy
        if (_scrcpy is not null)
        {
            await _scrcpy.DisposeAsync();
            _scrcpy = null;
        }

        // Remove legacy custom bp0 interface on teardown without affecting BP_NAT_OUT / BP_FLT_OUT / NOT_VPN
        try
        {
            await _adb.ShellCommandAsync(
                Descriptor.Serial,
                RootTProxyBootstrapper.LegacyInterfaceCleanupCommand,
                CancellationToken.None);
        }
        catch { /* best-effort teardown cleanup when ADB is already detached */ }

        // Release reverse port
        await _portMgr.ReleaseAsync(Descriptor.Serial, ct);

        _log.LogInformation("[{S}] Transport disconnected.", Descriptor.Serial);
    }

    public ValueTask<string> ShellAsync(string command, CancellationToken ct = default)
        => _adb.ShellCommandAsync(Descriptor.Serial, command, ct);

    public ValueTask PushFileAsync(ReadOnlyMemory<byte> data, string remotePath,
                                    int permissions = 0x1A4, CancellationToken ct = default)
        => _adb.PushFileAsync(Descriptor.Serial, data, remotePath, permissions, ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await DisconnectAsync();
        _stateSubject.OnCompleted();
        _stateSubject.Dispose();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private async Task RunVideoAndAutoHealLoopAsync(int screenW, int screenH, CancellationToken ct)
    {
        int consecutiveFailures = 0;
        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            var video = VideoSocket;
            if (video is not null)
            {
                await video.ReadLoopAsync(ct);
            }

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                break;

            int backoffMs = Math.Min(10_000, 1_000 * (1 << Math.Min(consecutiveFailures, 3)));
            _log.LogWarning("[{S}] scrcpy video loop exited unexpectedly — auto-restarting scrcpy-server in {Ms}ms...",
                Descriptor.Serial, backoffMs);

            try
            {
                await Task.Delay(backoffMs, ct);
                if (_scrcpy is not null)
                {
                    await _scrcpy.DisposeAsync();
                    _scrcpy = null;
                }

                var nextScrcpy = new ScrcpyServerManager(
                    _log.As<ScrcpyServerManager>(),
                    _adb,
                    Descriptor.Serial,
                    screenW, screenH,
                    _resolvedUhidProfile);

                try
                {
                    await nextScrcpy.StartAsync(_serverJar, ct);
                }
                catch
                {
                    await nextScrcpy.DisposeAsync();
                    throw;
                }

                _scrcpy = nextScrcpy;
                consecutiveFailures = 0;

                if (nextScrcpy.VideoSocket is not null && nextScrcpy.ControlSocket is not null)
                {
                    OnScrcpyReconnected?.Invoke(nextScrcpy.VideoSocket, nextScrcpy.ControlSocket);
                    _log.LogInformation("[{S}] scrcpy-server auto-restarted and stream recovered.", Descriptor.Serial);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                _log.LogWarning(ex, "[{S}] scrcpy auto-restart attempt failed (#{N}); retrying after backoff.", Descriptor.Serial, consecutiveFailures);
                try { await Task.Delay(1000, ct); } catch { break; }
            }
        }
    }

    /// <summary>Fires a trigger only if the FSM can accept it in the current state.</summary>
    private void SafeFire(TransportTrigger trigger)
    {
        if (_fsm.CanFire(trigger))
            _fsm.Fire(trigger);
    }
}
