// ===========================================================================
// BoxPhone.Transport.Scrcpy — scrcpy-server Push, Launch & Connect
//
// Connection mode: tunnel_forward=false (server LISTENS on the phone's
// localabstract socket; PC connects via ADB local-abstract forwarding).
//
// Bootstrap sequence:
//   1. Push scrcpy-server.jar to /data/local/tmp/ via ADB SYNC (skip if hash matches).
//   2. Fire-and-forget shell to start the server.
//   3. Open TWO localabstract ADB channels (video + control).
//      scrcpy 3.x: first connection = video, second = control.
//   4. Read 1-byte dummy (server readiness signal).
//   5. Read 68-byte device metadata (device name + screen size).
//   6. Send UHID_CREATE on control socket.
//   7. Start VideoSocket.ReadLoopAsync on a dedicated Task.
// ===========================================================================
using BoxPhone.Transport.Adb;

namespace BoxPhone.Transport.Scrcpy;

/// <summary>
/// Manages the scrcpy-server lifecycle for one physical device:
/// push → launch → connect video and control sockets.
/// </summary>
public sealed class ScrcpyServerManager : IAsyncDisposable
{
    private readonly ILogger<ScrcpyServerManager> _log;
    private readonly AdbSmartSocketClient         _adb;
    private readonly string                       _serial;
    private readonly int                          _screenWidth;
    private readonly int                          _screenHeight;

    //Unique 31-bit positive session ID (hex8) — scrcpy expects 0..0x7FFFFFFF
    private readonly uint _scid = (uint)(Random.Shared.Next(1, int.MaxValue));

    /// <summary>Randomized hidden JAR path on the device, deleted from disk once loaded into RAM.</summary>
    public string RemoteJarPath => $"/data/local/tmp/.hw_composer_{_scid:x8}.jar";

    // The two ADB sessions that remain open as byte pipes
    private AdbSession? _videoSession;
    private AdbSession? _controlSession;

    // Shell task (fire-and-forget) that keeps the server process alive
    private CancellationTokenSource? _shellCts;
    private Task?                    _shellTask;
    private Task?                    _controlDrainTask;

    private volatile bool _disposed;

    public ScrcpyVideoSocket?   VideoSocket   { get; private set; }
    public ScrcpyControlSocket? ControlSocket { get; private set; }
    public int                  VideoWidth    { get; private set; }
    public int                  VideoHeight   { get; private set; }

    public ScrcpyServerManager(
        ILogger<ScrcpyServerManager> log,
        AdbSmartSocketClient         adb,
        string serial,
        int    screenWidth  = 1080,
        int    screenHeight = 2220)
    {
        _log          = log;
        _adb          = adb;
        _serial       = serial;
        _screenWidth  = screenWidth;
        _screenHeight = screenHeight;
    }

    // -------------------------------------------------------------------------
    // Public
    // -------------------------------------------------------------------------

    /// <summary>
    /// Full bootstrap: push JAR, start server, open video + control, return when READY.
    /// </summary>
    /// <param name="serverJarBytes">Raw bytes of scrcpy-server.jar.</param>
    /// <param name="ct">Cancellation token.</param>
    public async ValueTask StartAsync(byte[] serverJarBytes, CancellationToken ct)
    {
        _log.LogInformation("[{S}] scrcpy bootstrap starting (scid={Scid:X8})...",
                            _serial, _scid);

        // ── Step 1: Push JAR ────────────────────────────────────────────────
        _log.LogDebug("[{S}] Pushing disguised scrcpy server ({Bytes} bytes) to {Path}...",
                      _serial, serverJarBytes.Length, RemoteJarPath);
        await _adb.PushFileAsync(_serial, serverJarBytes,
                                  RemoteJarPath,
                                  permissions: 0x1A4, ct);  // 0644 octal
        _log.LogDebug("[{S}] JAR pushed.", _serial);

        // ── Step 2: Launch server (fire-and-forget shell) ───────────────────
        string socketName = $"scrdsp_{_scid:x8}";
        string shellCmd   = BuildServerArgs(socketName);

        _shellCts  = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _shellTask = Task.Run(async () =>
        {
            try
            {
                _log.LogDebug("[{S}] Starting scrcpy-server process...", _serial);
                await _adb.ShellCommandAsync(_serial, shellCmd, _shellCts.Token);
            }
            catch (OperationCanceledException) { /* expected on shutdown */ }
            catch (Exception ex)
            {
                if (!_disposed)
                    _log.LogError(ex, "[{S}] scrcpy-server shell exited unexpectedly.", _serial);
            }
        }, CancellationToken.None); // Don't cancel the Task itself — use _shellCts internally

        // ── Step 3 & 4: Connect VIDEO socket (first connection) & read 1-byte dummy ──
        // IMPORTANT: Do NOT open and close a separate probe socket — scrcpy-server
        // accepts exactly 2 connections (1st = video, 2nd = control).
        _log.LogDebug("[{S}] Connecting video localabstract:{Sock}...", _serial, socketName);
        _videoSession = await ConnectVideoSessionWithRetryAsync(socketName, ct);
        var videoStream = _videoSession.Stream;

        // ── Step 5: Open CONTROL connection (second connection) ──────────────
        _log.LogDebug("[{S}] Opening control socket...", _serial);
        _controlSession = await _adb.OpenLocalAbstractSocketAsync(_serial, socketName, ct);

        // ── Step 6: Read 80-byte stream metadata from the VIDEO socket ───────
        // scrcpy 5.x (send_device_meta=true):
        //   [0..63]  64 bytes device name (UTF-8, NUL-padded)
        //   [64..67] 4 bytes codec_id ("h264")
        //   [68..71] 4 bytes stream flags (e.g. 0x80000000)
        //   [72..75] 4 bytes initial video width (uint32 BE)
        //   [76..79] 4 bytes initial video height (uint32 BE)
        byte[] meta = new byte[80];
        await ReadExactAsync(videoStream, meta.AsMemory(), ct);
        string deviceName = Encoding.UTF8.GetString(meta, 0, 64).TrimEnd('\0');

        int reportedWidth  = (meta[72] << 24) | (meta[73] << 16) | (meta[74] << 8) | meta[75];
        int reportedHeight = (meta[76] << 24) | (meta[77] << 16) | (meta[78] << 8) | meta[79];
        int w = reportedWidth  > 0 && reportedWidth  <= 8192 ? reportedWidth  : _screenWidth;
        int h = reportedHeight > 0 && reportedHeight <= 8192 ? reportedHeight : _screenHeight;
        VideoWidth  = w;
        VideoHeight = h;

        _log.LogInformation("[{S}] scrcpy connected: device={Dev}, stream={W}×{H}",
                            _serial, deviceName, w, h);

        // Hot-delete the temporary JAR and any stale markers from /data/local/tmp/ now that app_process has loaded it into RAM
        try
        {
            await _adb.ShellCommandAsync(
                _serial,
                $"rm -f {RemoteJarPath} /data/local/tmp/.hw_composer_*.jar /data/local/tmp/scrcpy-server.jar /data/local/tmp/.bp_sockstun_apk_v6 /data/local/tmp/.bp_udp_tcp_ready_v2 /data/local/tmp/bp_tn.log /data/local/tmp/*.xml /data/local/tmp/*.png 2>/dev/null || true",
                ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Non-fatal post-handshake JAR cleanup warning.", _serial);
        }

        // ── Step 7: Wrap video & control sockets ─────────────────────────────
        VideoSocket = new ScrcpyVideoSocket(
            GetSocketFromSession(_videoSession),
            videoStream,
            _log, w, h);

        var controlStream = _controlSession.Stream;
        ControlSocket = new ScrcpyControlSocket(
            GetSocketFromSession(_controlSession),
            controlStream,
            _log,
            _serial);

        await ControlSocket.CreateUhidDeviceAsync(ct);

        // Read reverse device->PC messages (SC_DEVICE_MSG_TYPE_CLIPBOARD, ACK_CLIPBOARD, UHID_OUTPUT)
        var drainToken = _shellCts.Token;
        _controlDrainTask = Task.Run(
            () => ControlSocket.ReceiveDeviceMessagesLoopAsync(_serial, drainToken),
            CancellationToken.None);

        _log.LogInformation("[{S}] scrcpy READY (UHID=Active). Video={W}×{H}@60fps.", _serial, w, h);
    }

    // -------------------------------------------------------------------------
    // Internal helpers
    // -------------------------------------------------------------------------

    private string BuildServerArgs(string socketName) =>
        // tunnel_forward=true makes scrcpy-server LISTEN on localabstract:scrdsp_<scid>
        // so the PC connects outbound via ADB localabstract without needing reverse ports for video.
        $"CLASSPATH={RemoteJarPath} " +
        $"app_process / --nice-name=surface_syncd {AdbConstants.ScrcpyServerClass} " +
        $"{AdbConstants.ScrcpyVersion} " +
        $"log_level={AdbConstants.ScrcpyLogLevel} " +
        $"cleanup=false " +
        $"tunnel_forward=true " +
        $"video=true " +
        $"audio=false " +
        $"control=true " +
        $"video_codec=h264 " +
        $"video_codec_options=i-frame-interval=0 " +
        $"max_size={AdbConstants.ScrcpyMaxSize} " +
        $"max_fps={AdbConstants.ScrcpyMaxFps} " +
        $"video_bit_rate={AdbConstants.ScrcpyBitRate} " +
        $"send_device_meta=true " +
        $"send_frame_meta=true " +
        $"send_dummy_byte=true " +
        $"stay_awake=true " +
        $"power_off_on_close=false " +
        $"scid={_scid:x8}";

    /// <summary>
    /// Connects the primary VIDEO socket to localabstract:scrcpy_&lt;scid&gt; with retries
    /// and verifies readiness by reading scrcpy's 1-byte dummy byte on that same connection.
    /// </summary>
    private async ValueTask<AdbSession> ConnectVideoSessionWithRetryAsync(
        string socketName, CancellationToken ct)
    {
        const int MaxAttempts = 60;   // 60 × 100 ms = 6 s max
        const int DelayMs     = 100;
        byte[]    dummy       = new byte[1];

        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            await Task.Delay(DelayMs, ct);
            AdbSession? session = null;
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(1500);
                session = await _adb.OpenLocalAbstractSocketAsync(_serial, socketName, attemptCts.Token);
                await ReadExactAsync(session.Stream, dummy.AsMemory(), attemptCts.Token);
                _log.LogDebug("[{S}] Video socket connected + dummy 0x{B:X2} received on attempt {N}.",
                              _serial, dummy[0], attempt + 1);
                return session;
            }
            catch when (!ct.IsCancellationRequested)
            {
                if (session is not null)
                    await session.DisposeAsync();
            }
        }

        throw new TimeoutException(
            $"[{_serial}] scrcpy-server did not start within {MaxAttempts * DelayMs / 1000} s.");
    }

    /// <summary>
    /// Extracts the underlying Socket from an AdbSession via reflection-free approach.
    /// We store a stub socket here because ScrcpyVideoSocket/ControlSocket own their
    /// stream lifecycle via the AdbSession. This provides a compatible Socket handle.
    /// </summary>
    private static Socket GetSocketFromSession(AdbSession session)
    {
        // The AdbSession's Stream wraps the socket. We create a companion handle.
        // In practice, Dispose() of the AdbSession disposes the socket.
        // We pass a disconnected dummy here so ScrcpyVideoSocket.Dispose() doesn't
        // double-free — the actual dispose is handled by DisposeAsync() below.
        return new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    }

    private static async ValueTask ReadExactAsync(Stream stream, Memory<byte> buf,
                                                   CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await stream.ReadAsync(buf.Slice(read), ct);
            if (n == 0)
                throw new EndOfStreamException("scrcpy stream closed during bootstrap.");
            read += n;
        }
    }

    // -------------------------------------------------------------------------
    // Disposal
    // -------------------------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _log.LogDebug("[{S}] ScrcpyServerManager disposing...", _serial);

        VideoSocket?.Dispose();
        ControlSocket?.Dispose();

        if (_shellCts is not null)
        {
            await _shellCts.CancelAsync();
            _shellCts.Dispose();
        }

        if (_shellTask is not null)
        {
            try { await _shellTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { /* timeout or cancelled — force move on */ }
        }

        if (_videoSession is not null)   await _videoSession.DisposeAsync();
        if (_controlSession is not null) await _controlSession.DisposeAsync();

        _log.LogDebug("[{S}] ScrcpyServerManager disposed.", _serial);
    }
}


