using System.Collections.Concurrent;

namespace BoxPhone.Server.Services;

/// <summary>Global registry: serial → H264FrameDecoder instance (for keyframe replay).</summary>
public static class DecoderRegistry
{
    private static readonly ConcurrentDictionary<string, BoxPhone.Runtime.Vision.H264FrameDecoder>
        _registry = new();

    public static void Register(string serial, BoxPhone.Runtime.Vision.H264FrameDecoder decoder)
        => _registry[serial] = decoder;

    public static void Unregister(string serial) => _registry.TryRemove(serial, out _);

    public static bool TryGet(string serial, out BoxPhone.Runtime.Vision.H264FrameDecoder? decoder)
        => _registry.TryGetValue(serial, out decoder);
}
