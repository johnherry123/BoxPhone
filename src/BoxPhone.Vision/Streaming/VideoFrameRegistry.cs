using System.Collections.Concurrent;

namespace BoxPhone.Vision;

// -------------------------------------------------------------------------
// Global registries (static — populated by DeviceFleetManager at runtime)
// -------------------------------------------------------------------------

/// <summary>Global registry: serial → ChannelReader&lt;H264NalUnit&gt; and multi-subscriber broadcaster.</summary>
public static class VideoFrameRegistry
{
    private static readonly ConcurrentDictionary<string, ChannelReader<H264NalUnit>>
        _registry = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, VideoNalBroadcaster>
        _broadcasters = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string serial, ChannelReader<H264NalUnit> reader)
        => _registry[serial] = reader;

    public static void RegisterBroadcaster(string serial, VideoNalBroadcaster broadcaster)
        => _broadcasters[serial] = broadcaster;

    public static void Unregister(string serial)
    {
        _registry.TryRemove(serial, out _);
        if (_broadcasters.TryRemove(serial, out var b))
            b.CompleteAll();
    }

    public static bool TryGet(string serial, out ChannelReader<H264NalUnit>? reader)
        => _registry.TryGetValue(serial, out reader);

    /// <summary>
    /// Subscribes an independent per-WebSocket ChannelReader if a live broadcaster is registered;
    /// otherwise falls back to the legacy single ChannelReader for unit tests.
    /// </summary>
    public static IDisposable Subscribe(string serial, out ChannelReader<H264NalUnit>? reader)
    {
        if (_broadcasters.TryGetValue(serial, out var broadcaster))
            return broadcaster.Subscribe(out reader);

        if (_registry.TryGetValue(serial, out reader))
            return NoopDisposable.Instance;

        reader = null;
        return NoopDisposable.Instance;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
