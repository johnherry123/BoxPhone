using System.Collections.Concurrent;

namespace BoxPhone.Server.Services;

/// <summary>
/// Thread-safe pub-sub fan-out hub for H.264 NAL units of a single device.
/// Allows multiple browser tabs and Captcha modals to view the same device concurrently.
/// </summary>
public sealed class VideoNalBroadcaster
{
    private readonly ConcurrentDictionary<Guid, Channel<H264NalUnit>> _subscribers = new();

    public IDisposable Subscribe(out ChannelReader<H264NalUnit> reader)
    {
        var id = Guid.NewGuid();
        var ch = Channel.CreateBounded<H264NalUnit>(new BoundedChannelOptions(24)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = ch;
        reader = ch.Reader;
        return new Subscription(this, id);
    }

    public void Publish(H264NalUnit nal)
    {
        foreach (var kv in _subscribers)
            kv.Value.Writer.TryWrite(nal);
    }

    public void CompleteAll()
    {
        foreach (var kv in _subscribers)
            kv.Value.Writer.TryComplete();
        _subscribers.Clear();
    }

    private void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
            ch.Writer.TryComplete();
    }

    private sealed class Subscription(VideoNalBroadcaster owner, Guid id) : IDisposable
    {
        public void Dispose() => owner.Unsubscribe(id);
    }
}
