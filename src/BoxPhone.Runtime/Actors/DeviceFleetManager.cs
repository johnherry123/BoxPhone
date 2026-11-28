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
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.IpVerification;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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
    private readonly HardKillSwitch                 _killSwitch;
    private readonly IpAuditorService               _auditor;
    private readonly DeviceActorSupervisor          _supervisor;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceActor>
        _actors = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceTransportAdapter>
        _transports = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte>
        _connecting = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task?                    _watchTask;
    private readonly BoxPhone.Runtime.Workflow.IWorkflowRunner? _workflowRunner;

    public DeviceFleetManager(
        ILogger<DeviceFleetManager>  log,
        ILoggerFactory               loggerFactory,
        IDeviceTransportFactory      transportFactory,
        IUpstreamProxyFactory        proxyFactory,
        HardKillSwitch               killSwitch,
        IpAuditorService             auditor,
        DeviceActorSupervisor        supervisor,
        BoxPhone.Runtime.Workflow.IWorkflowRunner? workflowRunner = null)
    {
        _workflowRunner   = workflowRunner;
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
                foreach (string serial in knownSerials.Except(currentSet))
                {
                    _log.LogInformation("[Fleet] Device unplugged: {Serial}", serial);
                    _ = Task.Run(() => OnDeviceDisconnectedAsync(serial), ct);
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

    private async Task OnDeviceConnectedAsync(string serial, CancellationToken ct)
    {
        try
        {
            // Build transport, proxy, and actor
            var transport = await _transportFactory.CreateAsync(serial, ct);
            var proxy     = _proxyFactory.Create(serial);

            var actorLogger = _loggerFactory.CreateLogger<DeviceActor>();

            var actor = new DeviceActor(
                actorLogger,
                transport.Descriptor,
                transport,  // IHardwareInputSink (DeviceTransportAdapter implements both)
                transport,  // IVideoFrameSource
                proxy,
                _killSwitch,
                _auditor);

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
        catch (Exception ex)
        {
            _log.LogError(ex, "[Fleet] Failed to start actor for {Serial}.", serial);
            try { await Task.Delay(1_500, ct); } catch { }
        }
        finally
        {
            _connecting.TryRemove(serial, out _);
        }
    }

    private async Task OnDeviceDisconnectedAsync(string serial)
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

// =============================================================================
// Factory interfaces (implemented in Server/Transport layers)
// =============================================================================

/// <summary>Factory tạo IDeviceTransport cho từng serial.</summary>
public interface IDeviceTransportFactory
{
    ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct);
    ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct);
}

/// <summary>Factory tạo IUpstreamProxy cho từng serial.</summary>
public interface IUpstreamProxyFactory
{
    IUpstreamProxy Create(string serial);
}

/// <summary>
/// Adapter exposing IDeviceTransport as both IHardwareInputSink and IVideoFrameSource.
/// The underlying transport must separately implement hardware input injection via
/// ScrcpySession control channel — ShellAsync is NOT used for touch events.
/// </summary>
public sealed class DeviceTransportAdapter : IHardwareInputSink, IVideoFrameSource, IAsyncDisposable
{
    private readonly IDeviceTransport     _transport;
    private readonly IHardwareInputSink   _inputSink;
    private readonly Channel<H264NalUnit>? _ownedChannel;
    private readonly Func<ValueTask>?     _onDispose;

    public DeviceDescriptor           Descriptor { get; }
    public ChannelReader<H264NalUnit> NalUnits   { get; }

    public DeviceTransportAdapter(
        IDeviceTransport             transport,
        IHardwareInputSink           inputSink,
        ChannelReader<H264NalUnit>?  nalUnits  = null,
        Func<ValueTask>?             onDispose = null)
    {
        _transport = transport;
        _inputSink = inputSink;
        _onDispose = onDispose;
        Descriptor = transport.Descriptor;

        if (nalUnits is not null)
        {
            NalUnits = nalUnits;
        }
        else
        {
            _ownedChannel = Channel.CreateBounded<H264NalUnit>(
                new BoundedChannelOptions(32)
                {
                    FullMode     = BoundedChannelFullMode.DropOldest,
                    SingleReader = false,
                    SingleWriter = true
                });
            NalUnits = _ownedChannel.Reader;
        }
    }

    // All touch/key events go through the real ScrcpySession UHID control channel,
    // never through adb shell input.
    public ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default)
        => _inputSink.InjectTouchAsync(touch, ct);

    public ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default)
        => _inputSink.InjectKeyAsync(key, ct);

    public ValueTask StartAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken ct = default)  => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _ownedChannel?.Writer.TryComplete();
        if (_onDispose is not null)
        {
            try { await _onDispose(); } catch { /* best-effort cleanup */ }
        }
        await _transport.DisposeAsync();
    }
}
