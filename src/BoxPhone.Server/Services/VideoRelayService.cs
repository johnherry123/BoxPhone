// ===========================================================================
// BoxPhone.Server.Services — Video Relay Service & WS Stream Handler
//
// Endpoint /ws/stream/{serial}:
//   • Accepts WebSocket.
//   • Immediately sends SPS+PPS+LastIDR keyframe replay buffer (<50ms).
//   • Concurrently:
//       – Streams H.264 NAL units from VideoFrameRegistry (backpressure: drop
//         P-frames to next IDR when WebSocket send buffer backs up).
//       – Receives 9-byte control packets: [OpCode:1][NormX:4f][NormY:4f].
//         OpCode 1=TouchBegin, 2=TouchMove, 3=TouchEnd, 4=KeyPress.
//   • Sync Broadcast: master serial can replicate touches to slave serials
//     with Gaussian jitter σ=0.02 on X/Y via POST /api/broadcast-groups.
//
// Frame format sent to browser:
//   [8 bytes: PTS uint64 LE] [1 byte: isKeyFrame 0|1] [N bytes: NAL data]
// ===========================================================================
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;

namespace BoxPhone.Server.Services;

/// <summary>
/// Full production WebSocket H.264 multiplexer with 9-byte control receive
/// and Sync Broadcast support.
/// </summary>
public sealed class VideoRelayService
{
    private readonly DeviceActorSupervisor         _supervisor;
    private readonly ILogger<VideoRelayService>    _log;

    // Sync broadcast groups: masterSerial → set of slave serials
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _broadcastGroups = new();

    // Frame header layout: [PTS:8][IsKeyFrame:1] = 9 bytes total
    private const int FrameHeaderSize = 9;

    // Control packet layout: [OpCode:1][NormX:4f LE][NormY:4f LE] = 9 bytes
    private const int ControlPacketSize = 9;

    public VideoRelayService(
        DeviceActorSupervisor      supervisor,
        ILogger<VideoRelayService> log)
    {
        _supervisor = supervisor;
        _log        = log;
    }

    // -------------------------------------------------------------------------
    // Sync Broadcast group management
    // -------------------------------------------------------------------------

    /// <summary>Register slaveSerial as a slave of masterSerial for touch replication.</summary>
    public void AddSlave(string masterSerial, string slaveSerial)
        => _broadcastGroups
            .GetOrAdd(masterSerial, _ => new ConcurrentDictionary<string, byte>())
            .TryAdd(slaveSerial, 0);

    /// <summary>Remove slave from broadcast group.</summary>
    public void RemoveSlave(string masterSerial, string slaveSerial)
    {
        if (_broadcastGroups.TryGetValue(masterSerial, out var slaves))
            slaves.TryRemove(slaveSerial, out _);
    }

    // -------------------------------------------------------------------------
    // Main WebSocket handler
    // -------------------------------------------------------------------------

    private readonly ConcurrentDictionary<string, long> _lastResetVideoTick = new(StringComparer.OrdinalIgnoreCase);

    private void RequestFreshIdrThrottled(string serial, int minIntervalMs = 400)
    {
        long now = Environment.TickCount64;
        long prev = _lastResetVideoTick.GetOrAdd(serial, 0L);
        if (now - prev < minIntervalMs) return;
        _lastResetVideoTick[serial] = now;

        if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await ctrl.ResetVideoAsync(CancellationToken.None); }
                catch { }
            });
        }
    }

    public async Task HandleAsync(
        HttpContext ctx,
        string serial,
        CancellationToken ct,
        Func<bool>? canControl = null,
        bool allowSyncBroadcast = true)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        if (!_supervisor.TryGet(serial, out var actor) || actor is null)
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
        _log.LogInformation("[Stream] WS connected for {S}.", serial);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            // 0. Replay cached keyframe immediately (<5ms), then nudge scrcpy to emit a fresh live IDR
            await SendKeyframeReplayAsync(ws, serial, linked.Token);

            if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ctrl.WakeScreenAsync(CancellationToken.None);
                        await ctrl.ResetVideoAsync(CancellationToken.None);
                    }
                    catch { }
                });
            }

            // 2. Run stream+control concurrently; cancel both when one exits
            var streamTask  = StreamNalUnitsAsync(ws, serial, linked.Token);
            var controlTask = ReceiveControlPacketsAsync(ws, serial, canControl, allowSyncBroadcast, linked.Token);

            var completed = await Task.WhenAny(streamTask, controlTask);
            await linked.CancelAsync();

            // Await the other task to surface any exception
            await Task.WhenAll(streamTask, controlTask).ContinueWith(_ => { });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            _log.LogInformation("[Stream] WS closed for {S}: {E}", serial, ex.Message);
        }
        finally
        {
            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None); }
                catch { /* ignore */ }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Keyframe replay
    // -------------------------------------------------------------------------

    private async Task SendKeyframeReplayAsync(WebSocket ws, string serial, CancellationToken ct)
    {
        // Retrieve SPS/PPS + IDR from DecoderRegistry (populated by RealDeviceTransportFactory)
        if (!DecoderRegistry.TryGet(serial, out var decoder) || decoder is null) return;

        var (spsPps, lastIdr, idrPts) = decoder.GetKeyframeReplayBuffer();
        if (lastIdr is null || lastIdr.Length == 0) return;

        // Combine SPS+PPS + IDR into one complete Annex-B access unit if lastIdr does not already start with SPS
        byte[] replayPayload;
        if (spsPps is { Length: > 0 } && !StartsWithSpsNal(lastIdr))
        {
            replayPayload = new byte[spsPps.Length + lastIdr.Length];
            spsPps.CopyTo(replayPayload, 0);
            lastIdr.CopyTo(replayPayload.AsSpan(spsPps.Length));
        }
        else
        {
            replayPayload = lastIdr;
        }

        // Send [SPS+PPS+IDR] immediately (<5ms); browser H264Player flushes DPB on Frame #1
        // and re-primes the reference IDR so static screens paint immediately at 60 FPS.
        await SendNalFrameAsync(ws, replayPayload, idrPts, isKeyFrame: true, ct);
    }

    private static bool StartsWithSpsNal(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 5 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1)
            return (data[4] & 0x1F) == 7;
        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1)
            return (data[3] & 0x1F) == 7;
        return false;
    }

    // -------------------------------------------------------------------------
    // NAL stream with backpressure-driven P-frame drop
    // -------------------------------------------------------------------------

    private async Task StreamNalUnitsAsync(WebSocket ws, string serial, CancellationToken ct)
    {
        using var subscription = VideoFrameRegistry.Subscribe(serial, out var reader);
        if (reader is null) return;

        bool pendingBackpressure = false;
        var sendSw = System.Diagnostics.Stopwatch.StartNew();

        while (await reader.WaitToReadAsync(ct))
        {
            if (ws.State != WebSocketState.Open) break;

            // Drain batch if multiple NALs queued: if a fresh IDR keyframe arrived behind stale P-frames,
            // jump straight to the latest IDR so remote 4G viewers NEVER accumulate lag!
            var pendingBatch = new List<BoxPhone.Shared.Models.H264NalUnit>(4);
            int lastKeyIdx = -1;
            while (reader.TryRead(out var item))
            {
                if (item.PresentationTimestampUs < 0) continue;
                if (item.IsKeyFrame) lastKeyIdx = pendingBatch.Count;
                pendingBatch.Add(item);
            }

            if (pendingBatch.Count == 0) continue;

            int startIdx = 0;
            if (lastKeyIdx > 0)
            {
                // Newer keyframe is already here — drop all older frames before it for 0ms real-time catch-up!
                startIdx = lastKeyIdx;
                pendingBackpressure = false;
            }
            else if (pendingBatch.Count > 12)
            {
                // Client network fell >12 frames (~350ms) behind without a keyframe — request fresh IDR immediately!
                pendingBackpressure = true;
                RequestFreshIdrThrottled(serial);
                continue;
            }

            for (int i = startIdx; i < pendingBatch.Count; i++)
            {
                var nal = pendingBatch[i];
                if (pendingBackpressure)
                {
                    if (!nal.IsKeyFrame) continue;
                    pendingBackpressure = false;
                }

                try
                {
                    sendSw.Restart();
                    await SendNalFrameAsync(ws, nal.Data.ToArray(), nal.PresentationTimestampUs,
                                             nal.IsKeyFrame, ct);
                    sendSw.Stop();

                    // Only drop to next IDR if TCP send genuinely stalled >120ms while backlog is building
                    if (sendSw.ElapsedMilliseconds > 120 && !nal.IsKeyFrame && reader.Count > 4)
                    {
                        pendingBackpressure = true;
                        RequestFreshIdrThrottled(serial);
                        break;
                    }
                }
                catch (WebSocketException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    pendingBackpressure = true;
                    break;
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 9-byte control packet receive loop
    // -------------------------------------------------------------------------

    private async Task ReceiveControlPacketsAsync(
        WebSocket ws,
        string serial,
        Func<bool>? canControl,
        bool allowSyncBroadcast,
        CancellationToken ct)
    {
        byte[] buf = new byte[ControlPacketSize];

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            int bytesRead = 0;
            try
            {
                // Read exactly 9 bytes (may come in multiple receives)
                while (bytesRead < ControlPacketSize)
                {
                    var result = await ws.ReceiveAsync(
                        buf.AsMemory(bytesRead, ControlPacketSize - bytesRead), ct);

                    if (result.MessageType == WebSocketMessageType.Close) return;
                    bytesRead += result.Count;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (WebSocketException)         { return; }

            if (bytesRead < ControlPacketSize) continue;

            byte  opCode = buf[0];
            if (opCode == 0x05)
            {
                // Viewer requested an immediate fresh IDR keyframe (safe even in View-Only mode)
                RequestFreshIdrThrottled(serial, minIntervalMs: 200);
                continue;
            }

            // Server-enforced View-Only gate for Customer Share Links
            if (canControl is not null && !canControl())
                continue;

            float normX  = MemoryMarshal.Read<float>(buf.AsSpan(1, 4));
            float normY  = MemoryMarshal.Read<float>(buf.AsSpan(5, 4));

            await DispatchControlAsync(serial, opCode, normX, normY, allowSyncBroadcast, ct);
        }
    }

    private async Task DispatchControlAsync(
        string serial, byte opCode, float normX, float normY, bool allowSyncBroadcast, CancellationToken ct)
    {
        TouchPhase? phase = opCode switch
        {
            0x01 => TouchPhase.Begin,
            0x02 => TouchPhase.Move,
            0x03 => TouchPhase.End,
            _    => null
        };

        if (phase.HasValue)
        {
            var touch = new HardwareTouch(0, Math.Clamp(normX, 0f, 1f), Math.Clamp(normY, 0f, 1f), 200, phase.Value);

            // Direct zero-latency hardware injection (<0.5ms, never blocked by slow actor tasks, zero random jitter!)
            if (ScrcpyControlRegistry.TryGet(serial, out var directCtrl) && directCtrl is not null)
            {
                var (w, h) = ScrcpyControlRegistry.GetScreenSize(serial);
                await directCtrl.InjectTouchAsync(touch, w, h, ct);
            }
            else
            {
                await _supervisor.SendAsync(serial, new ActorMessage.InjectManualTouch(touch), ct);
            }

            // Sync Broadcast to slaves if registered on server (disabled for isolated customer links)
            if (allowSyncBroadcast && _broadcastGroups.TryGetValue(serial, out var slaves) && slaves.Count > 0)
            {
                foreach (var slaveSerial in slaves.Keys)
                {
                    var slaveTouch = new HardwareTouch(0, Math.Clamp(normX, 0f, 1f), Math.Clamp(normY, 0f, 1f), 200, phase.Value);
                    if (ScrcpyControlRegistry.TryGet(slaveSerial, out var sCtrl) && sCtrl is not null)
                    {
                        var (sw, sh) = ScrcpyControlRegistry.GetScreenSize(slaveSerial);
                        await sCtrl.InjectTouchAsync(slaveTouch, sw, sh, ct);
                    }
                    else
                    {
                        await _supervisor.SendAsync(slaveSerial, new ActorMessage.InjectManualTouch(slaveTouch), ct);
                    }
                }
            }
        }
        else if (opCode == 0x04)
        {
            int keyCode = (int)MathF.Round(normX);
            if (ScrcpyControlRegistry.TryGet(serial, out var directCtrl) && directCtrl is not null)
            {
                await directCtrl.InjectKeyAsync(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Down), ct);
                await Task.Delay(25, ct);
                await directCtrl.InjectKeyAsync(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Up), ct);
            }
            else
            {
                await _supervisor.SendAsync(serial,
                    new ActorMessage.InjectManualKey(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Down)), ct);
                await Task.Delay(25, ct);
                await _supervisor.SendAsync(serial,
                    new ActorMessage.InjectManualKey(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Up)), ct);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task SendNalFrameAsync(
        WebSocket ws, byte[] nalData, long pts, bool isKeyFrame, CancellationToken ct)
    {
        int    totalSize = FrameHeaderSize + nalData.Length;
        byte[] sendBuf   = ArrayPool<byte>.Shared.Rent(totalSize);
        try
        {
            // Header: [PTS: 8 bytes LE][IsKeyFrame: 1 byte]
            BitConverter.TryWriteBytes(sendBuf.AsSpan(0, 8), (ulong)pts);
            sendBuf[8] = isKeyFrame ? (byte)1 : (byte)0;
            nalData.CopyTo(sendBuf.AsSpan(FrameHeaderSize));

            await ws.SendAsync(
                sendBuf.AsMemory(0, totalSize),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sendBuf);
        }
    }
}

// -------------------------------------------------------------------------
// Global registries (static — populated by DeviceFleetManager at runtime)
// -------------------------------------------------------------------------

/// <summary>Global registry: serial → ChannelReader&lt;H264NalUnit&gt; and multi-subscriber broadcaster.</summary>
public static class VideoFrameRegistry
{
    private static readonly ConcurrentDictionary<string, ChannelReader<H264NalUnit>>
        _registry = new();

    private static readonly ConcurrentDictionary<string, VideoNalBroadcaster>
        _broadcasters = new();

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
