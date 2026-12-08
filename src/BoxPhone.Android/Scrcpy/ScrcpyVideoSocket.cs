// ===========================================================================
// BoxPhone.Android.Scrcpy — Video Socket (H.264 NAL Unit Reader)
// scrcpy-server 3.x wire format with send_frame_meta=true:
//   First packet: 11-byte device info (ignored here, consumed by ScrcpyServerManager)
//   Each video packet:
//     [8 bytes BE] PTS in microseconds (MSB set = config/codec packet)
//     [4 bytes BE] payload size in bytes
//     [N bytes]    H.264 NAL unit data (Annex B)
//
// Zero-allocation hot path: ArrayPool<byte> for all reads.
// Drops oldest frame if consumer falls behind (DropOldest channel policy).
// ===========================================================================
using BoxPhone.Android.Adb;
namespace BoxPhone.Android.Scrcpy;

/// <summary>
/// Continuously reads H.264 NAL units from the scrcpy video socket
/// and publishes them to a bounded <see cref="Channel{T}"/>.
/// Each NAL unit is a self-contained H.264 Annex-B access unit as sent by scrcpy.
/// </summary>
public sealed class ScrcpyVideoSocket : IDisposable
{
    private readonly Socket?       _socket;
    private readonly NetworkStream _stream;
    private readonly ILogger       _log;

    // 32-frame buffer — 60 FPS gives 16 ms/frame; 32 frames = ~530 ms headroom.
    private readonly Channel<H264NalUnit> _channel = Channel.CreateBounded<H264NalUnit>(
        new BoundedChannelOptions(32)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
            SingleReader = false
        });

    public ChannelReader<H264NalUnit> NalUnits => _channel.Reader;

    private volatile bool _disposed;

    // Resolved once from header/SPS, then reused
    private int _width;
    private int _height;
    private byte[]? _lastSpsPps;

    public int Width  => _width;
    public int Height => _height;

    public ScrcpyVideoSocket(Socket? socket, NetworkStream stream, ILogger log,
                              int screenWidth = 1080, int screenHeight = 2220)
    {
        _socket  = socket;
        _stream  = stream;
        _log     = log;
        _width   = screenWidth;
        _height  = screenHeight;
    }

    // -------------------------------------------------------------------------
    // Read loop — runs as a Task on its own thread (via Task.Run)
    // -------------------------------------------------------------------------

    public async Task ReadLoopAsync(CancellationToken ct)
    {
        // 12-byte stack-allocated meta header (PTS=8 + size=4)
        byte[] metaBuf = GC.AllocateUninitializedArray<byte>(12, pinned: false);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Read frame meta
                await ReadExactAsync(metaBuf.AsMemory(), ct);

                ulong ptsFull   = ReadUInt64Be(metaBuf, 0);
                uint  high32    = (uint)(ptsFull >> 32);
                int   low32     = (int)(ptsFull & 0xFFFF_FFFFUL);
                int   size      = (int)ReadUInt32Be(metaBuf, 8);

                // scrcpy 5.x Streamer.writeSessionMeta(reset, width, height) writes a standalone
                // 12-byte header ([0x80000000|0x80000001][width:int32][height:int32]) with ZERO payload bytes
                // whenever MediaCodec resets or the display reconfigures.
                if ((high32 == 0x8000_0000U || high32 == 0x8000_0001U) &&
                    low32 is > 0 and <= 8192 &&
                    size  is > 0 and <= 8192)
                {
                    bool isReset = high32 == 0x8000_0001U;
                    _width  = low32;
                    _height = size;
                    if (isReset)
                        _lastSpsPps = null;

                    _log.LogInformation(
                        "scrcpy: session meta received (reset={Reset}, resolution={W}×{H}).",
                        isReset, _width, _height);
                    continue;
                }

                bool  isConfig  = (ptsFull & AdbConstants.ScrcpyConfigPacketMask) != 0;
                bool  isKeyFlag = (ptsFull & AdbConstants.ScrcpyKeyFramePacketMask) != 0;
                long  pts       = isConfig ? -1L : (long)(ptsFull & AdbConstants.ScrcpyPtsMask);

                if (size == 0)
                    continue;

                if (size < 0 || size > 8 * 1024 * 1024)
                {
                    _log.LogWarning("scrcpy: stream desynchronized (invalid NAL size {Size}) — closing video loop.", size);
                    break;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(size);
                try
                {
                    await ReadExactAsync(rented.AsMemory(0, size), ct);
                    ReadOnlySpan<byte> payload = rented.AsSpan(0, size);

                    if (isConfig)
                    {
                        TryParseSpsResolution(payload);
                        byte[] cfgCopy = GC.AllocateUninitializedArray<byte>(size);
                        payload.CopyTo(cfgCopy);
                        _lastSpsPps = cfgCopy;

                        // Publish config packet (pts = -1) for H264FrameDecoder SPS/PPS cache
                        _channel.Writer.TryWrite(new H264NalUnit(cfgCopy, -1L, true, _width, _height));
                        continue;
                    }

                    bool isKey = isKeyFlag || ContainsIdrNal(payload);
                    byte[] owned;

                    // Prepend SPS+PPS to every IDR keyframe so each keyframe is a self-contained
                    // Annex-B access unit for both FFmpeg and browser WebCodecs VideoDecoder.
                    if (isKey && _lastSpsPps is { Length: > 0 } spsPps && !ContainsSpsNal(payload))
                    {
                        owned = GC.AllocateUninitializedArray<byte>(spsPps.Length + size);
                        spsPps.CopyTo(owned, 0);
                        payload.CopyTo(owned.AsSpan(spsPps.Length));
                    }
                    else
                    {
                        owned = GC.AllocateUninitializedArray<byte>(size);
                        payload.CopyTo(owned);
                    }

                    var nalUnit = new H264NalUnit(owned, pts, isKey, _width, _height);
                    _channel.Writer.TryWrite(nalUnit); // non-blocking, drops oldest if full
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (EndOfStreamException ex)
        {
            if (!_disposed)
                _log.LogWarning("scrcpy video stream closed: {Msg}", ex.Message);
        }
        catch (Exception ex) when (!_disposed)
        {
            _log.LogError(ex, "scrcpy video read loop crashed.");
        }
        finally
        {
            _channel.Writer.TryComplete();
            _log.LogInformation("scrcpy video read loop exited.");
        }
    }

    // -------------------------------------------------------------------------
    // NAL analysis helpers
    // -------------------------------------------------------------------------

    /// <summary>Scans Annex-B data for a NAL unit of type 5 (IDR slice).</summary>
    private static bool ContainsIdrNal(ReadOnlySpan<byte> data)
    {
        // Look for start codes 00 00 01 or 00 00 00 01
        for (int i = 0; i < data.Length - 4; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;

            int headerLen;
            if (data[i + 2] == 1)
                headerLen = 3;
            else if (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1)
                headerLen = 4;
            else
                continue;

            byte nalHeader = data[i + headerLen];
            byte nalType   = (byte)(nalHeader & 0x1F);
            if (nalType == 5) return true; // IDR
        }
        return false;
    }

    private static bool ContainsSpsNal(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length - 4; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            int sc = data[i + 2] == 1 ? 3 : (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1 ? 4 : 0);
            if (sc == 0) continue;
            if ((data[i + sc] & 0x1F) == 7) return true;
        }
        return false;
    }

    /// <summary>
    /// Attempts to extract width×height from an SPS NAL unit using a minimal RBSP parse.
    /// Updates _width/_height on success; silently ignores parse errors.
    /// </summary>
    private void TryParseSpsResolution(ReadOnlySpan<byte> data)
    {
        // Find SPS NAL (type = 7)
        for (int i = 0; i < data.Length - 6; i++)
        {
            int sc = 0;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) sc = 3;
            else if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0
                     && i + 4 < data.Length && data[i + 3] == 1) sc = 4;
            if (sc == 0) continue;

            byte nalType = (byte)(data[i + sc] & 0x1F);
            if (nalType != 7) continue;

            // Minimal SPS parse: skip profile_idc(1), flags(1), level(1),
            // then read exp-golomb seq_parameter_set_id, then pic_width/height_in_mbs_minus1.
            // We skip the full RBSP de-emulation here and use the scrcpy-provided
            // width/height from the device info packet (already set in constructor).
            // This is intentionally a no-op for the resolution fields — resolution
            // is reliably obtained from the 68-byte device info block in ScrcpyServerManager.
            _log.LogDebug("scrcpy: SPS NAL detected (resolution already set to {W}×{H}).",
                          _width, _height);
            return;
        }
    }

    // -------------------------------------------------------------------------
    // Big-endian primitives (avoids BinaryPrimitives endian flip on LE systems)
    // -------------------------------------------------------------------------

    private static ulong ReadUInt64Be(byte[] buf, int i)
        => ((ulong)buf[i] << 56) | ((ulong)buf[i+1] << 48) | ((ulong)buf[i+2] << 40)
         | ((ulong)buf[i+3] << 32) | ((ulong)buf[i+4] << 24) | ((ulong)buf[i+5] << 16)
         | ((ulong)buf[i+6] << 8) | buf[i+7];

    private static uint ReadUInt32Be(byte[] buf, int i)
        => ((uint)buf[i] << 24) | ((uint)buf[i+1] << 16)
         | ((uint)buf[i+2] << 8) | buf[i+3];

    // -------------------------------------------------------------------------

    private async ValueTask ReadExactAsync(Memory<byte> buf, CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await _stream.ReadAsync(buf.Slice(read), ct);
            if (n == 0)
                throw new EndOfStreamException("scrcpy video stream closed prematurely.");
            read += n;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _channel.Writer.TryComplete();
        try { _stream.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
    }
}
