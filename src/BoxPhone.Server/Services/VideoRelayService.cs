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

namespace BoxPhone.Server.Services;

/// <summary>
/// Full production WebSocket H.264 multiplexer with 9-byte control receive
/// and Sync Broadcast support.
/// </summary>
public sealed class VideoRelayService
{
    private readonly DeviceActorSupervisor         _supervisor;
    private readonly ILogger<VideoRelayService>    _log;
    private readonly DeviceControlLeaseManager?    _leases;
    private readonly RemoteControlAuditTracker?    _diagnostics;
    private readonly ShopeeAuthSessionManager?     _authSessions;

    // Sync broadcast groups: masterSerial → set of slave serials (case-insensitive)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _broadcastGroups =
        new(StringComparer.OrdinalIgnoreCase);

    // Frame header layout: [PTS:8][IsKeyFrame:1] = 9 bytes total
    private const int FrameHeaderSize = 9;

    // Control packet layout: [OpCode:1][NormX:4f LE][NormY:4f LE] = 9 bytes
    private const int ControlPacketSize = 9;
    private const int MaxControlDrainBytes = 4096;

    public VideoRelayService(
        DeviceActorSupervisor      supervisor,
        ILogger<VideoRelayService> log,
        DeviceControlLeaseManager? leases       = null,
        RemoteControlAuditTracker? diagnostics  = null,
        ShopeeAuthSessionManager?  authSessions = null)
    {
        _supervisor   = supervisor;
        _log          = log;
        _leases       = leases;
        _diagnostics  = diagnostics;
        _authSessions = authSessions;
    }

    // -------------------------------------------------------------------------
    // Sync Broadcast group management
    // -------------------------------------------------------------------------

    /// <summary>Register slaveSerial as a slave of masterSerial for touch replication.</summary>
    public void AddSlave(string masterSerial, string slaveSerial)
        => _broadcastGroups
            .GetOrAdd(masterSerial, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase))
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

    public async Task HandleAsync(
        HttpContext ctx,
        string serial,
        CancellationToken ct,
        Func<bool>? canControl = null,
        bool allowSyncBroadcast = true,
        string? controllerId = null)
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

        using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
        string controlSessionId = $"ws-{Guid.NewGuid():N}"[..11];
        string? corrId = _authSessions?.GetSnapshot(serial).CorrelationId;
        if (string.IsNullOrWhiteSpace(corrId)) corrId = null;

        _diagnostics?.BeginControlSession(
            serial,
            controlSessionId,
            string.IsNullOrWhiteSpace(controllerId) ? "ws" : controllerId,
            corrId);
        _log.LogInformation("[Stream:{Ctl}] WS connected for {S}.", controlSessionId, serial);

        using var linked   = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var sendLock = new SemaphoreSlim(1, 1);
        string endReason = "NormalClosure";

        try
        {
            // 0. Replay cached SPS+PPS+IDR keyframe immediately (<5ms)
            // NOTE: Do NOT call ctrl.WakeScreenAsync() on every WS connection — scrcpy stay_awake=true
            // and svc power stayon usb already keep the screen awake, whereas KEYCODE_WAKEUP (224)
            // via InputManager injects a synthetic KeyEvent(deviceId=-1, Injected) into the foreground app!
            await SendKeyframeReplayAsync(ws, sendLock, serial, linked.Token);

            // 2. Run stream+control concurrently; cancel both when one exits
            var streamTask  = StreamNalUnitsAsync(ws, sendLock, serial, linked.Token);
            var controlTask = ReceiveControlPacketsAsync(
                ws, sendLock, serial, controlSessionId, canControl, allowSyncBroadcast, controllerId, linked.Token);

            await Task.WhenAny(streamTask, controlTask);
            await linked.CancelAsync();

            try
            {
                await Task.WhenAll(streamTask, controlTask);
            }
            catch (OperationCanceledException) { endReason = "Cancelled"; }
            catch (Exception ex) when (ex is not WebSocketException && ex is not IOException)
            {
                endReason = $"RelayError:{ex.GetType().Name}";
                _diagnostics?.SetConnectionState(serial, "Degraded", ex.Message);
                _log.LogWarning(ex, "[Stream:{Ctl}] Unexpected relay task error for {S}.", controlSessionId, serial);
            }
        }
        catch (OperationCanceledException) { endReason = "Cancelled"; }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            endReason = $"WsClosed:{ex.GetType().Name}";
            _diagnostics?.SetConnectionState(serial, "Disconnected", ex.Message);
            _log.LogInformation("[Stream:{Ctl}] WS closed for {S}: {E}", controlSessionId, serial, ex.Message);
        }
        finally
        {
            _diagnostics?.EndControlSession(serial, controlSessionId, endReason, corrId);
            if (ws.State == WebSocketState.Open)
            {
                bool locked = false;
                try
                {
                    locked = await sendLock.WaitAsync(TimeSpan.FromSeconds(1));
                    if (locked && ws.State == WebSocketState.Open)
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", closeCts.Token);
                    }
                }
                catch { /* ignore */ }
                finally
                {
                    if (locked) sendLock.Release();
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Keyframe replay
    // -------------------------------------------------------------------------

    private async Task SendKeyframeReplayAsync(WebSocket ws, SemaphoreSlim sendLock, string serial, CancellationToken ct)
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
        await SendNalFrameAsync(ws, sendLock, replayPayload, idrPts, isKeyFrame: true, ct);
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

    private async Task StreamNalUnitsAsync(WebSocket ws, SemaphoreSlim sendLock, string serial, CancellationToken ct)
    {
        using var subscription = VideoFrameRegistry.Subscribe(serial, out var reader);
        if (reader is null) return;

        bool pendingBackpressure = false;
        var sendSw = System.Diagnostics.Stopwatch.StartNew();
        Task<bool>? pendingReadTask = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (ws.State != WebSocketState.Open) break;

                // Reuse single WaitToReadAsync task across keepalive ticks (channel has SingleReader=true).
                pendingReadTask ??= reader.WaitToReadAsync(ct).AsTask();
                using var keepaliveDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delayTask = Task.Delay(TimeSpan.FromSeconds(20), keepaliveDelayCts.Token);
                var completed = await Task.WhenAny(pendingReadTask, delayTask);

                if (completed != pendingReadTask)
                {
                    if (ct.IsCancellationRequested || ws.State != WebSocketState.Open) break;
                    try
                    {
                        await SendKeepaliveAsync(ws, sendLock, ct);
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        return;
                    }
                    continue;
                }

                await keepaliveDelayCts.CancelAsync();
                bool hasData = await pendingReadTask;
                pendingReadTask = null;
                if (!hasData) break;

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
                    // Client network fell >12 frames (~350ms) behind without a keyframe — wait cleanly for next 1s IDR
                    pendingBackpressure = true;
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
                        await SendNalFrameAsync(ws, sendLock, nal.Data, nal.PresentationTimestampUs,
                                                 nal.IsKeyFrame, ct);
                        sendSw.Stop();

                        // Only drop to next IDR if TCP send genuinely stalled >120ms while backlog is building
                        if (sendSw.ElapsedMilliseconds > 120 && !nal.IsKeyFrame && reader.Count > 4)
                        {
                            pendingBackpressure = true;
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
        finally
        {
            if (pendingReadTask is not null)
                _ = pendingReadTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    // -------------------------------------------------------------------------
    // 9-byte control packet receive loop
    // -------------------------------------------------------------------------

    private async Task ReceiveControlPacketsAsync(
        WebSocket ws,
        SemaphoreSlim sendLock,
        string serial,
        string controlSessionId,
        Func<bool>? canControl,
        bool allowSyncBroadcast,
        string? controllerId,
        CancellationToken ct)
    {
        byte[] buf   = new byte[ControlPacketSize];
        byte[] drain = new byte[256];
        bool   hasOpenTouch = false;
        float  lastTouchX = 0f, lastTouchY = 0f;

        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                int bytesRead = 0;
                bool isBinary = true;
                bool oversized = false;
                try
                {
                    // Read a single complete WebSocket control message enforcing exact 9-byte binary framing
                    ValueWebSocketReceiveResult result;
                    do
                    {
                        int remaining = ControlPacketSize - bytesRead;
                        result = await ws.ReceiveAsync(
                            remaining > 0 ? buf.AsMemory(bytesRead, remaining) : drain.AsMemory(),
                            ct);

                        if (result.MessageType == WebSocketMessageType.Close) return;
                        if (result.MessageType != WebSocketMessageType.Binary) isBinary = false;

                        if (remaining > 0)
                            bytesRead += result.Count;
                        else
                        {
                            oversized = true;
                            bytesRead += result.Count;
                            if (bytesRead > MaxControlDrainBytes) return;
                        }
                    }
                    while (!result.EndOfMessage);
                }
                catch (OperationCanceledException) { return; }
                catch (WebSocketException)         { return; }

                if (!isBinary || oversized || bytesRead != ControlPacketSize)
                    continue;

                byte  opCode = buf[0];
                if (opCode == 0x05)
                {
                    // Safe keyframe replay on viewer request (NEVER call ResetVideoAsync, which alters scrcpy framing!)
                    await SendKeyframeReplayAsync(ws, sendLock, serial, ct);
                    continue;
                }

                // Server-enforced View-Only gate for Customer Share Links + exclusive operator lease check
                if (canControl is not null && !canControl())
                {
                    _diagnostics?.RecordLeaseBlocked(serial, controlSessionId);
                    continue;
                }
                if (_leases is not null && !_leases.CanControl(serial, controllerId))
                {
                    _diagnostics?.RecordLeaseBlocked(serial, controlSessionId);
                    continue;
                }

                float normX = MemoryMarshal.Read<float>(buf.AsSpan(1, 4));
                float normY = MemoryMarshal.Read<float>(buf.AsSpan(5, 4));
                if (!float.IsFinite(normX) || !float.IsFinite(normY))
                {
                    _diagnostics?.RecordDuplicateDropped(serial, controlSessionId, "non_finite_coords");
                    continue;
                }

                if (opCode == 0x01) // TouchBegin
                {
                    if (hasOpenTouch && Math.Abs(normX - lastTouchX) < 0.002f && Math.Abs(normY - lastTouchY) < 0.002f)
                    {
                        _diagnostics?.RecordDuplicateDropped(serial, controlSessionId, "duplicate_touch_begin");
                        continue;
                    }
                    hasOpenTouch = true;
                    lastTouchX = normX;
                    lastTouchY = normY;
                }
                else if (opCode == 0x02) // TouchMove
                {
                    hasOpenTouch = true;
                    lastTouchX = normX;
                    lastTouchY = normY;
                }
                else if (opCode == 0x03) // TouchEnd
                {
                    if (!hasOpenTouch)
                    {
                        _diagnostics?.RecordDuplicateDropped(serial, controlSessionId, "orphan_touch_end");
                        continue;
                    }
                    hasOpenTouch = false;
                    lastTouchX = normX;
                    lastTouchY = normY;
                }

                await DispatchControlAsync(serial, opCode, normX, normY, allowSyncBroadcast, ct);
            }
        }
        finally
        {
            // If browser/network disconnects mid-drag, emit a clean TouchEnd so Android UHID never stays pressed down.
            if (hasOpenTouch)
            {
                try
                {
                    using var releaseCts = new CancellationTokenSource(500);
                    await DispatchControlAsync(serial, 0x03, lastTouchX, lastTouchY, allowSyncBroadcast: false, releaseCts.Token);
                }
                catch { /* best effort cleanup */ }
            }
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
                    try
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
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _log.LogDebug(ex, "[Stream] Sync broadcast touch skip for slave {Slave}.", slaveSerial);
                    }
                }
            }
        }
        else if (opCode == 0x04)
        {
            int keyCode = (int)MathF.Round(normX);
            if (keyCode is <= 0 or > 350) return;

            if (ScrcpyControlRegistry.TryGet(serial, out var directCtrl) && directCtrl is not null)
            {
                await directCtrl.InjectKeyAsync(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Down), ct);
                try
                {
                    await Task.Delay(25, ct);
                }
                finally
                {
                    using var upCts = new CancellationTokenSource(1_000);
                    try { await directCtrl.InjectKeyAsync(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Up), upCts.Token); } catch { }
                }
            }
            else
            {
                await _supervisor.SendAsync(serial,
                    new ActorMessage.InjectManualKey(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Down)), ct);
                try
                {
                    await Task.Delay(25, ct);
                }
                finally
                {
                    using var upCts = new CancellationTokenSource(1_000);
                    try
                    {
                        await _supervisor.SendAsync(serial,
                            new ActorMessage.InjectManualKey(new HardwareKey((AndroidKeyCode)keyCode, KeyAction.Up)), upCts.Token);
                    }
                    catch { }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static readonly byte[] KeepalivePayload = [0x00];

    private static async Task SendKeepaliveAsync(WebSocket ws, SemaphoreSlim sendLock, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            await sendLock.WaitAsync(ct);
            acquired = true;
            if (ws.State != WebSocketState.Open) return;
            await ws.SendAsync(KeepalivePayload, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
        finally
        {
            if (acquired) sendLock.Release();
        }
    }

    private static async Task SendNalFrameAsync(
        WebSocket ws, SemaphoreSlim sendLock, ReadOnlyMemory<byte> nalData, long pts, bool isKeyFrame, CancellationToken ct)
    {
        int    totalSize = FrameHeaderSize + nalData.Length;
        byte[] sendBuf   = ArrayPool<byte>.Shared.Rent(totalSize);
        bool   acquired  = false;
        try
        {
            // Header: [PTS: 8 bytes LE][IsKeyFrame: 1 byte]
            BitConverter.TryWriteBytes(sendBuf.AsSpan(0, 8), (ulong)pts);
            sendBuf[8] = isKeyFrame ? (byte)1 : (byte)0;
            nalData.Span.CopyTo(sendBuf.AsSpan(FrameHeaderSize));

            await sendLock.WaitAsync(ct);
            acquired = true;
            if (ws.State != WebSocketState.Open) return;

            await ws.SendAsync(
                sendBuf.AsMemory(0, totalSize),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                ct);
        }
        finally
        {
            if (acquired) sendLock.Release();
            ArrayPool<byte>.Shared.Return(sendBuf);
        }
    }
}
