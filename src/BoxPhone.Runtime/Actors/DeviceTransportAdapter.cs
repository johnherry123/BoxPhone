namespace BoxPhone.Runtime.Actors;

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
