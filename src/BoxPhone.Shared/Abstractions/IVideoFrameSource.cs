using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>Nguồn phát khung hình H.264 từ scrcpy-server.</summary>
public interface IVideoFrameSource
{
    ChannelReader<H264NalUnit> NalUnits { get; }
    ValueTask StartAsync(CancellationToken ct = default);
    ValueTask StopAsync(CancellationToken ct = default);
}
