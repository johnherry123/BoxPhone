using System.Collections.Concurrent;

namespace BoxPhone.Vision;

/// <summary>Global registry: serial → H264FrameDecoder instance (for keyframe replay).</summary>
public static class DecoderRegistry
{
    private static readonly ConcurrentDictionary<string, BoxPhone.Vision.H264FrameDecoder>
        _registry = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string serial, BoxPhone.Vision.H264FrameDecoder decoder)
        => _registry[serial] = decoder;

    public static void Unregister(string serial) => _registry.TryRemove(serial, out _);

    public static bool TryGet(string serial, out BoxPhone.Vision.H264FrameDecoder? decoder)
        => _registry.TryGetValue(serial, out decoder);
}
