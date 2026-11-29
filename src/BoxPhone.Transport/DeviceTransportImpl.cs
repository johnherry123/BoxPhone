// ===========================================================================
// BoxPhone.Transport — DeviceTransportImpl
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
using BoxPhone.Transport.Adb;
using BoxPhone.Transport.Port;
using BoxPhone.Transport.Scrcpy;
using Stateless;

namespace BoxPhone.Transport;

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
        byte[]                       serverJar)
    {
        _log       = log;
        _adb       = adb;
        _portMgr   = portMgr;
        Descriptor = descriptor;
        _serverJar = serverJar;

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

            _scrcpy = new ScrcpyServerManager(
                _log.As<ScrcpyServerManager>(),
                _adb,
                Descriptor.Serial,
                screenW, screenH);

            await _scrcpy.StartAsync(_serverJar, ct);
            _fsm.Fire(TransportTrigger.ScrcpyOk);

            // ── 4. Start video read loop with automatic self-healing ──────────
            _readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _readLoopTask = Task.Run(
                () => RunVideoAndAutoHealLoopAsync(screenW, screenH, _readCts.Token),
                _readCts.Token);

            _fsm.Fire(TransportTrigger.ReadLoopStarted);
            _log.LogInformation("[{S}] Transport READY.", Descriptor.Serial);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[{S}] Transport connect failed.", Descriptor.Serial);
            SafeFire(TransportTrigger.Fault);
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
        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            var video = VideoSocket;
            if (video is not null)
            {
                await video.ReadLoopAsync(ct);
            }

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                break;

            _log.LogWarning("[{S}] scrcpy video loop exited unexpectedly — auto-restarting scrcpy-server in 1s...",
                Descriptor.Serial);

            try
            {
                await Task.Delay(1000, ct);
                if (_scrcpy is not null)
                {
                    await _scrcpy.DisposeAsync();
                    _scrcpy = null;
                }

                var nextScrcpy = new ScrcpyServerManager(
                    _log.As<ScrcpyServerManager>(),
                    _adb,
                    Descriptor.Serial,
                    screenW, screenH);

                await nextScrcpy.StartAsync(_serverJar, ct);
                _scrcpy = nextScrcpy;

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
                _log.LogWarning(ex, "[{S}] scrcpy auto-restart attempt failed; retrying in 2s...", Descriptor.Serial);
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

// ── Trigger enum for the state machine ──────────────────────────────────────

internal enum TransportTrigger
{
    Connect,
    AdbOk,
    ReversePortOk,
    ScrcpyOk,
    ReadLoopStarted,
    Disconnect,
    Fault
}

// ── Logger cast helper (avoids Microsoft.Extensions.DI reflection) ───────────

internal static class LoggerExtensions
{
    public static ILogger<T> As<T>(this ILogger logger) =>
        logger is ILogger<T> typed ? typed : new TypedLogger<T>(logger);
}

internal sealed class TypedLogger<T>(ILogger inner) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel)
        => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                             Exception? exception, Func<TState, Exception?, string> formatter)
        => inner.Log(logLevel, eventId, state, exception, formatter);
}
