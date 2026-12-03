// ===========================================================================
// BoxPhone.Runtime.Actors — DeviceFleetManager
//
// Lắng nghe AdbSocketClient.TrackDevicesAsync (Layer 1) để:
//   • Tự động khởi tạo DeviceActor + Socks5TunnelBridge khi cắm cáp USB.
//   • Tự động thu hồi (Dispose) Actor + giải phóng reverse port khi rút cáp.
//   • Phân phối dải cổng 10801..10899 tự động (chia sẻ với ReversePortManager).
//
// DeviceFleetManager là IHostedService → đăng ký vào DI để chạy background.
// ===========================================================================
using Microsoft.Extensions.Hosting;

namespace BoxPhone.Runtime.Actors;

/// <summary>
/// Fleet manager: auto-detect device hotplug events và quản lý vòng đời Actor.
/// </summary>
public sealed class DeviceFleetManager : IHostedService, IAsyncDisposable
{
    private readonly ILogger<DeviceFleetManager>    _log;
    private readonly ILoggerFactory                 _loggerFactory;
    private readonly IDeviceTransportFactory        _transportFactory;
    private readonly IUpstreamProxyFactory          _proxyFactory;
    private readonly IKillSwitch                    _killSwitch;
    private readonly IIpAuditor                     _auditor;
    private readonly DeviceActorSupervisor          _supervisor;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceActor>
        _actors = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceTransportAdapter>
        _transports = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte>
        _connecting = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte>
        _disconnecting = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>
        _serialLocks = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task?                    _watchTask;
    private readonly BoxPhone.Runtime.Workflow.IWorkflowRunner? _workflowRunner;
    private readonly IVisionEngine?                             _visionEngine;

    public DeviceFleetManager(
        ILogger<DeviceFleetManager>  log,
        ILoggerFactory               loggerFactory,
        IDeviceTransportFactory      transportFactory,
        IUpstreamProxyFactory        proxyFactory,
        IKillSwitch                  killSwitch,
        IIpAuditor                   auditor,
        DeviceActorSupervisor        supervisor,
        BoxPhone.Runtime.Workflow.IWorkflowRunner? workflowRunner = null,
        IVisionEngine?                             visionEngine   = null)
    {
        _workflowRunner   = workflowRunner;
        _visionEngine     = visionEngine;
        _log              = log;
        _loggerFactory    = loggerFactory;
        _transportFactory = transportFactory;
        _proxyFactory     = proxyFactory;
        _killSwitch       = killSwitch;
        _auditor          = auditor;
        _supervisor       = supervisor;
    }

    // -------------------------------------------------------------------------
    // IHostedService
    // -------------------------------------------------------------------------

    public Task StartAsync(CancellationToken ct)
    {
        _cts       = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _watchTask = Task.Run(() => WatchDevicesAsync(_cts.Token), CancellationToken.None);
        _log.LogInformation("DeviceFleetManager started — watching for USB hotplug events.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_cts is not null) await _cts.CancelAsync();
        if (_watchTask is not null)
        {
            try { await _watchTask.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch { /* timeout or cancelled — force dispose */ }
        }
        _log.LogInformation("DeviceFleetManager stopped.");
    }

    // -------------------------------------------------------------------------
    // Hotplug watch loop
    // -------------------------------------------------------------------------

    private async Task WatchDevicesAsync(CancellationToken ct)
    {
        // Poll ADB daemon for device changes every 500ms.
        // A production upgrade replaces this with AdbSocketClient.TrackDevicesAsync
        // which holds a persistent host:track-devices connection with zero polling.
        var knownSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<string> current = await _transportFactory.GetConnectedSerialsAsync(ct);
                var currentSet = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);

                // New devices (plugged in, or recovering from an earlier transient connect error)
                foreach (string serial in currentSet)
                {
                    if (!_actors.ContainsKey(serial) && _connecting.TryAdd(serial, 0))
                    {
                        _log.LogInformation("[Fleet] New device detected: {Serial}", serial);
                        _ = Task.Run(() => OnDeviceConnectedAsync(serial, ct), ct);
                    }
                }

                // Removed devices (unplugged)
                foreach (string serial in knownSerials.Except(currentSet, StringComparer.OrdinalIgnoreCase))
                {
                    if (_disconnecting.TryAdd(serial, 0))
                    {
                        _log.LogInformation("[Fleet] Device unplugged: {Serial}", serial);
                        _ = Task.Run(() => OnDeviceDisconnectedAsync(serial), CancellationToken.None);
                    }
                }

                knownSerials.Clear();
                foreach (var s in currentSet)
                {
                    if (_actors.ContainsKey(s) || _connecting.ContainsKey(s))
                        knownSerials.Add(s);
                }

                await Task.Delay(500, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[Fleet] Watch loop error. Retrying in 2s.");
                await Task.Delay(2_000, ct);
            }
        }
    }

    private SemaphoreSlim GetSerialLock(string serial)
        => _serialLocks.GetOrAdd(serial, _ => new SemaphoreSlim(1, 1));

    private async Task OnDeviceConnectedAsync(string serial, CancellationToken ct)
    {
        bool backoffAfterError = false;
        var  serialLock        = GetSerialLock(serial);
        bool acquired          = false;

        try
        {
            await serialLock.WaitAsync(ct);
            acquired = true;

            if (_actors.ContainsKey(serial))
                return;

            // Build transport, proxy, and actor
            var transport = await _transportFactory.CreateAsync(serial, ct);
            DeviceActor? actor = null;
            try
            {
                if (ct.IsCancellationRequested)
                {
                    await transport.DisposeAsync();
                    return;
                }

                var proxy       = _proxyFactory.Create(serial);
                var actorLogger = _loggerFactory.CreateLogger<DeviceActor>();

                actor = new DeviceActor(
                    actorLogger,
                    transport.Descriptor,
                    transport,  // IHardwareInputSink (DeviceTransportAdapter implements both)
                    transport,  // IVideoFrameSource
                    proxy,
                    _killSwitch,
                    _auditor,
                    _visionEngine);

                if (_actors.TryAdd(serial, actor))
                {
                    _transports[serial] = transport;
                    actor.AttachWorkflowRunner(_workflowRunner);
                    _supervisor.Register(actor);
                    actor.Start(ct);
                    actor.MarkBootstrapped();
                    _log.LogInformation("[Fleet] Actor started and Idle for {Serial}.", serial);
                }
                else
                {
                    await actor.DisposeAsync();
                    await transport.DisposeAsync();
                }
            }
            catch
            {
                if (actor is not null && !_actors.ContainsKey(serial))
                    try { await actor.DisposeAsync(); } catch { }
                if (!_transports.ContainsKey(serial))
                    try { await transport.DisposeAsync(); } catch { }
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogError(ex, "[Fleet] Failed to start actor for {Serial}.", serial);
            backoffAfterError = true;
        }
        finally
        {
            if (acquired) serialLock.Release();
        }

        try
        {
            if (backoffAfterError && !ct.IsCancellationRequested)
                await Task.Delay(1_500, ct);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _connecting.TryRemove(serial, out _);
        }
    }

    private async Task OnDeviceDisconnectedAsync(string serial)
    {
        var serialLock = GetSerialLock(serial);
        await serialLock.WaitAsync(CancellationToken.None);
        try
        {
            if (_actors.TryRemove(serial, out var actor))
            {
                await _supervisor.UnregisterAsync(serial);
                await actor.DisposeAsync();
                _log.LogInformation("[Fleet] Actor disposed for {Serial}.", serial);
            }

            if (_transports.TryRemove(serial, out var transport))
            {
                try { await transport.DisposeAsync(); }
                catch (Exception ex) { _log.LogWarning(ex, "[Fleet] Transport dispose warning for {Serial}.", serial); }
            }
        }
        finally
        {
            _disconnecting.TryRemove(serial, out _);
            serialLock.Release();
        }
    }

    // -------------------------------------------------------------------------
    // Public queries
    // -------------------------------------------------------------------------

    public IReadOnlyList<DeviceActorSnapshot> GetAllSnapshots()
        => _supervisor.GetAllSnapshots();

    public bool TryGetActor(string serial, out DeviceActor? actor)
        => _actors.TryGetValue(serial, out actor);

    // -------------------------------------------------------------------------
    // IAsyncDisposable
    // -------------------------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }
        await _supervisor.DisposeAsync();
        foreach (var kv in _transports)
        {
            if (_transports.TryRemove(kv.Key, out var t))
            {
                try { await t.DisposeAsync(); } catch { }
            }
        }
    }
}
