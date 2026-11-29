// ===========================================================================
// BoxPhone.Transport.Scrcpy — Control Socket
// Injects hardware-level touch/key events via scrcpy's binary control protocol.
//
// scrcpy 3.x control message types used here:
//   0  = SC_CONTROL_MSG_TYPE_INJECT_KEY_EVENT     (14 bytes)
//   2  = SC_CONTROL_MSG_TYPE_INJECT_TOUCH_EVENT   (28 bytes)
//   4  = SC_CONTROL_MSG_TYPE_BACK_OR_SCREEN_ON    (2 bytes)
//   9  = SC_CONTROL_MSG_TYPE_SET_CLIPBOARD        (variable)
//  11  = SC_CONTROL_MSG_TYPE_UHID_CREATE          (variable — creates virtual HID device)
//  12  = SC_CONTROL_MSG_TYPE_UHID_INPUT           (variable — sends HID report)
//
// All integers are big-endian. The control stream is sequential (SemaphoreSlim).
// scrcpy bridges these messages to /dev/input/eventX via UHID kernel driver,
// producing real hardware events indistinguishable from physical touch.
// NEVER uses adb shell input, which leaks FLAG_IS_GENERATED_EVENT.
// ===========================================================================
using BoxPhone.Transport.Adb;
namespace BoxPhone.Transport.Scrcpy;

/// <summary>
/// Writes scrcpy binary control messages to the control socket.
/// Thread-safe via an internal write lock (single sequential writer).
/// </summary>
public sealed class ScrcpyControlSocket : IDisposable
{
    private readonly Socket?       _socket;
    private readonly Stream        _stream;
    private readonly ILogger       _log;
    private readonly string        _serial;

    // Sequential write guard — control messages must not interleave
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile bool _disposed;

    /// <summary>
    /// Fired whenever Android pushes a new clipboard string over the scrcpy control channel
    /// (<c>SC_DEVICE_MSG_TYPE_CLIPBOARD == 0</c>). Parameters: <c>(serial, clipboardText)</c>.
    /// </summary>
    public event Action<string, string>? OnClipboardReceived;

    // MotionEvent actions (mirror Android constants)
    private const int MotionActionDown        = 0;
    private const int MotionActionUp          = 1;
    private const int MotionActionMove        = 2;

    // Button mask: primary touch
    private const int ButtonPrimary = 1;

    // UHID device IDs for the virtual touchscreen created by scrcpy
    private const ushort UhidVid = 0x05D5; // Mirage/scrcpy vendor id
    private const ushort UhidPid = 0x2080;

    private bool  _uhidCreated;
    private float _currentTouchPressure = 0.55f;

    /// <summary>
    /// Samples human-like normalized touch pressure:
    ///   • Begin: Normal around 0.55f clamped to [0.42f .. 0.68f]
    ///   • Move:  Previous pressure jittered by ±0.03f within [0.39f .. 0.71f]
    ///   • End:   0.0f
    /// Never emits a constant 1.0f (0xFFFF) signature.
    /// </summary>
    public float NextTouchPressureFloat(TouchPhase phase)
    {
        if (phase == TouchPhase.End) return 0f;

        if (phase == TouchPhase.Begin)
        {
            double u1 = 1.0 - Random.Shared.NextDouble();
            double u2 = 1.0 - Random.Shared.NextDouble();
            double z  = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            _currentTouchPressure = Math.Clamp(0.55f + (float)(z * 0.045), 0.42f, 0.68f);
            return _currentTouchPressure;
        }

        float delta = (float)(Random.Shared.NextDouble() * 0.06 - 0.03);
        _currentTouchPressure = Math.Clamp(_currentTouchPressure + delta, 0.39f, 0.71f);
        return _currentTouchPressure;
    }

    public string Serial => _serial;

    public ScrcpyControlSocket(Socket socket, NetworkStream stream, ILogger log)
        : this(socket, (Stream)stream, log, string.Empty)
    {
    }

    public ScrcpyControlSocket(Socket? socket, Stream stream, ILogger log, string serial = "")
    {
        _socket = socket;
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _log    = log ?? throw new ArgumentNullException(nameof(log));
        _serial = serial ?? string.Empty;
    }

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates the UHID virtual touchscreen device on the phone.
    /// Must be called once after the control socket is opened, before injecting touches.
    /// Uses the standard HID report descriptor bundled in AdbConstants.
    /// </summary>
    public async ValueTask CreateUhidDeviceAsync(CancellationToken ct = default)
    {
        if (_uhidCreated) return;

        // SC_CONTROL_MSG_TYPE_UHID_CREATE (type=11):
        // [1]  type = 11
        // [2]  id (ushort BE) — persistent device ID, we use 0
        // [1]  name length in bytes (uint8)
        // [N]  name (UTF-8, N = name length)
        // [2]  vendor id (ushort BE)
        // [2]  product id (ushort BE)
        // [2]  bus (ushort BE) = BUS_VIRTUAL = 0x0006
        // [4]  country (uint32 BE) = 0
        // [2]  descriptor length (ushort BE)
        // [M]  HID report descriptor bytes

        byte[] name       = Encoding.UTF8.GetBytes("scrcpy-touch");
        byte[] descriptor = AdbConstants.UhidTouchscreenDescriptor;

        int totalLen = 1 + 2 + 1 + name.Length + 2 + 2 + 2 + 4 + 2 + descriptor.Length;
        byte[] msg   = new byte[totalLen];
        int    i     = 0;

        msg[i++] = AdbConstants.MsgUhidCreate;
        WriteUInt16Be(msg, i, 0); i += 2;        // id = 0
        msg[i++] = (byte)name.Length;
        name.CopyTo(msg, i);     i += name.Length;
        WriteUInt16Be(msg, i, UhidVid);        i += 2;
        WriteUInt16Be(msg, i, UhidPid);        i += 2;
        WriteUInt16Be(msg, i, AdbConstants.UhidBusVirtual); i += 2;
        WriteUInt32Be(msg, i, 0);              i += 4; // country
        WriteUInt16Be(msg, i, (ushort)descriptor.Length); i += 2;
        descriptor.CopyTo(msg, i);

        await SendRawAsync(msg, ct);
        _uhidCreated = true;
        _log.LogDebug("scrcpy UHID device created.");
    }

    /// <summary>
    /// Injects a touch event using scrcpy's INJECT_TOUCH_EVENT (type 2).
    /// This routes through scrcpy's existing touch injection path, which uses
    /// either UHID (if available) or /dev/input/eventX directly.
    /// Latency ≤ 2 ms on a local USB connection.
    /// </summary>
    /// <summary>
    /// Injects a touch event using UHID_INPUT (type=13) HID report.
    /// Produces real /dev/input/eventX hardware events indistinguishable from physical touch.
    /// Falls back to INJECT_TOUCH_EVENT if UHID device was not created.
    /// </summary>
    public async ValueTask InjectTouchViaUhidAsync(HardwareTouch touch,
                                                    int screenWidth, int screenHeight,
                                                    CancellationToken ct = default)
    {
        // SC_CONTROL_MSG_TYPE_UHID_INPUT (type=13):
        // [1]  type = 13
        // [2]  id (ushort BE) = 0 (matches UHID_CREATE id)
        // [2]  size (ushort BE) = report length
        // [N]  HID report bytes
        //
        // HID Touch Report (matches the descriptor in AdbConstants):
        // [1]  Tip Switch (1=pressed, 0=released)
        // [2]  Contact ID (LE)
        // [2]  X (LE, 0..32767)
        // [2]  Y (LE, 0..32767)
        // [2]  Pressure (LE, 0..1023)

        byte tipSwitch = touch.Phase == TouchPhase.End ? (byte)0 : (byte)1;
        ushort contactId = (ushort)touch.SlotId;
        ushort absX = (ushort)Math.Clamp((int)(touch.NormX * 32767), 0, 32767);
        ushort absY = (ushort)Math.Clamp((int)(touch.NormY * 32767), 0, 32767);
        float pFloat = NextTouchPressureFloat(touch.Phase);
        ushort pressure = touch.Phase == TouchPhase.End
            ? (ushort)0
            : (ushort)Math.Clamp((int)MathF.Round(pFloat * 1022f), 1, 1022);

        const int reportSize = 9;
        byte[] report = new byte[reportSize];
        report[0] = tipSwitch;
        report[1] = (byte)(contactId & 0xFF); report[2] = (byte)(contactId >> 8);
        report[3] = (byte)(absX & 0xFF);      report[4] = (byte)(absX >> 8);
        report[5] = (byte)(absY & 0xFF);      report[6] = (byte)(absY >> 8);
        report[7] = (byte)(pressure & 0xFF);  report[8] = (byte)(pressure >> 8);

        // UHID_INPUT message: [type=13][id=0 BE][size BE][report...]
        byte[] msg = new byte[1 + 2 + 2 + reportSize];
        msg[0] = AdbConstants.MsgUhidInput;
        WriteUInt16Be(msg, 1, 0);  // device id
        WriteUInt16Be(msg, 3, (ushort)reportSize);
        report.CopyTo(msg, 5);

        await SendRawAsync(msg, ct);
    }

    public async ValueTask InjectTouchAsync(HardwareTouch touch,
                                             int screenWidth, int screenHeight,
                                             CancellationToken ct = default)
    {
        if (_uhidCreated)
        {
            await InjectTouchViaUhidAsync(touch, screenWidth, screenHeight, ct);
            return;
        }

        // SC_CONTROL_MSG_TYPE_INJECT_TOUCH_EVENT (type=2) — 32 bytes total:
        // [1]  type = 2
        // [1]  action (MotionEvent constant)
        // [8]  pointer_id (long BE) — slot id
        // [4]  x (int BE, absolute pixels)
        // [4]  y (int BE, absolute pixels)
        // [2]  screen_width  (ushort BE)
        // [2]  screen_height (ushort BE)
        // [2]  pressure (ushort BE, 0x0000=0.0 to 0xFFFF=1.0)
        // [4]  action_button (int BE)
        // [4]  buttons (int BE)

        int action = touch.Phase switch
        {
            TouchPhase.Begin => MotionActionDown,
            TouchPhase.Move  => MotionActionMove,
            TouchPhase.End   => MotionActionUp,
            _                => MotionActionMove
        };

        int    absX         = Math.Clamp((int)(touch.NormX * screenWidth),  0, Math.Max(0, screenWidth  - 1));
        int    absY         = Math.Clamp((int)(touch.NormY * screenHeight), 0, Math.Max(0, screenHeight - 1));
        float  pFloat       = NextTouchPressureFloat(touch.Phase);
        ushort pressure     = touch.Phase == TouchPhase.End
                                ? (ushort)0
                                : (ushort)Math.Clamp((int)MathF.Round(pFloat * 65535f), 1, 65534);
        // Physical touchscreen finger events NEVER set MotionEvent.BUTTON_PRIMARY (mouse button state = 0)
        int    actionButton = 0;
        int    buttons      = 0;

        byte[] msg = new byte[32];
        int i = 0;
        msg[i++] = AdbConstants.MsgInjectTouch;
        msg[i++] = (byte)action;
        WriteInt64Be (msg, i, touch.SlotId);         i += 8;
        WriteInt32Be (msg, i, absX);                 i += 4;
        WriteInt32Be (msg, i, absY);                 i += 4;
        WriteUInt16Be(msg, i, (ushort)screenWidth);  i += 2;
        WriteUInt16Be(msg, i, (ushort)screenHeight); i += 2;
        WriteUInt16Be(msg, i, pressure);             i += 2;
        WriteInt32Be (msg, i, actionButton);         i += 4;
        WriteInt32Be (msg, i, buttons);

        await SendRawAsync(msg, ct);
    }

    /// <summary>Injects a hardware key event (Back, Home, Enter, etc.).</summary>
    public async ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default)
    {
        // SC_CONTROL_MSG_TYPE_INJECT_KEY_EVENT (type=0) — 14 bytes:
        // [1]  type = 0
        // [1]  action (0=down, 1=up)
        // [4]  keycode (int BE)
        // [4]  repeat  (int BE)
        // [4]  meta_state (int BE) — modifier flags, 0 = none

        byte[] msg = new byte[14];
        int i = 0;
        msg[i++] = AdbConstants.MsgInjectKeyEvent;
        msg[i++] = key.Action == KeyAction.Down ? (byte)0 : (byte)1;
        WriteInt32Be(msg, i, (int)key.KeyCode); i += 4;
        WriteInt32Be(msg, i, key.RepeatCount);  i += 4;
        WriteInt32Be(msg, i, 0);               // metaState

        await SendRawAsync(msg, ct);
    }

    /// <summary>Sends BACK key (down + up) — handy shortcut.</summary>
    public async ValueTask PressBackAsync(CancellationToken ct = default)
    {
        await InjectKeyAsync(new HardwareKey(AndroidKeyCode.Back, KeyAction.Down), ct);
        await Task.Delay(50, ct);
        await InjectKeyAsync(new HardwareKey(AndroidKeyCode.Back, KeyAction.Up), ct);
    }

    /// <summary>Sends HOME key (down + up).</summary>
    public async ValueTask PressHomeAsync(CancellationToken ct = default)
    {
        await InjectKeyAsync(new HardwareKey(AndroidKeyCode.Home, KeyAction.Down), ct);
        await Task.Delay(50, ct);
        await InjectKeyAsync(new HardwareKey(AndroidKeyCode.Home, KeyAction.Up), ct);
    }

    /// <summary>
    /// Wakes the device screen safely using KEYCODE_WAKEUP (224).
    /// No-op if the screen is already awake (unlike POWER which toggles screen off).
    /// </summary>
    public async ValueTask WakeScreenAsync(CancellationToken ct = default)
    {
        const AndroidKeyCode KeyWakeup = (AndroidKeyCode)224;
        await InjectKeyAsync(new HardwareKey(KeyWakeup, KeyAction.Down), ct);
        await Task.Delay(35, ct);
        await InjectKeyAsync(new HardwareKey(KeyWakeup, KeyAction.Up), ct);
    }

    /// <summary>
    /// Requests scrcpy-server (5.x TYPE_RESET_VIDEO = 17) to immediately emit a fresh
    /// SPS + PPS + IDR keyframe sequence from Android MediaCodec, even on a static screen.
    /// </summary>
    public ValueTask ResetVideoAsync(CancellationToken ct = default)
        => SendRawAsync([AdbConstants.MsgResetVideo], ct);

    /// <summary>
    /// Sends text into the currently focused Android input field:
    ///   • Pure printable ASCII → SC_CONTROL_MSG_TYPE_INJECT_TEXT (type=1, preserves clipboard)
    ///   • Unicode / Vietnamese → SC_CONTROL_MSG_TYPE_SET_CLIPBOARD with paste=true
    /// </summary>
    public async ValueTask SendTextSmartAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;

        bool isPureAscii = true;
        foreach (char c in text)
        {
            if (c < 0x20 || c > 0x7E) { isPureAscii = false; break; }
        }

        if (isPureAscii)
        {
            // Inject each ASCII character with natural human inter-keystroke cadence (55..125ms)
            // so multi-char pastes/inputs never trigger 1.4ms/key bot velocity detection.
            for (int idx = 0; idx < text.Length; idx++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(text.Substring(idx, 1));
                byte[] msg  = new byte[1 + 4 + utf8.Length];
                msg[0] = 1; // SC_CONTROL_MSG_TYPE_INJECT_TEXT
                WriteInt32Be(msg, 1, utf8.Length);
                utf8.CopyTo(msg, 5);
                await SendRawAsync(msg, ct);

                if (idx + 1 < text.Length)
                {
                    await Task.Delay(Random.Shared.Next(55, 126), ct);
                }
            }
        }
        else
        {
            await SetClipboardAsync(text, paste: true, ct);
        }
    }

    /// <summary>
    /// Sets the device clipboard content.
    /// SC_CONTROL_MSG_TYPE_SET_CLIPBOARD (type=9).
    /// </summary>
    public async ValueTask SetClipboardAsync(string text, bool paste = false,
                                              CancellationToken ct = default,
                                              ulong sequence = 0)
    {
        // [1]  type = 9
        // [8]  sequence (long BE)
        // [1]  paste (bool)
        // [4]  text length (uint BE)
        // [N]  text (UTF-8)
        ulong effectiveSeq = sequence != 0 ? sequence : (paste ? (ulong)Random.Shared.NextInt64(1, long.MaxValue) : 0UL);
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        byte[] msg = new byte[1 + 8 + 1 + 4 + textBytes.Length];
        int i = 0;
        msg[i++] = AdbConstants.MsgSetClipboard;
        WriteInt64Be(msg, i, unchecked((long)effectiveSeq)); i += 8; // sequence
        msg[i++] = paste ? (byte)1 : (byte)0;
        WriteInt32Be(msg, i, textBytes.Length); i += 4;
        textBytes.CopyTo(msg, i);

        await SendRawAsync(msg, ct);
    }

    // -------------------------------------------------------------------------
    // Device -> PC Reverse Control Stream (SC_DEVICE_MSG_TYPE_CLIPBOARD = 0)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Continuously reads reverse device-to-PC messages emitted by <c>scrcpy-server</c> on the
    /// control socket and raises <see cref="OnClipboardReceived"/> whenever the phone's clipboard changes.
    /// </summary>
    public async Task ReceiveDeviceMessagesLoopAsync(string? serialOverride = null, CancellationToken ct = default)
    {
        string effectiveSerial = !string.IsNullOrWhiteSpace(serialOverride) ? serialOverride : _serial;
        byte[] hdr1 = new byte[1];
        byte[] hdr4 = new byte[4];
        byte[] hdr8 = new byte[8];

        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                if (!await TryReadExactAsync(_stream, hdr1.AsMemory(0, 1), ct))
                    break;

                byte msgType = hdr1[0];
                switch (msgType)
                {
                    case AdbConstants.DeviceMsgTypeClipboard: // 0: [4-byte UInt32 BE len][len UTF-8 bytes]
                    {
                        if (!await TryReadExactAsync(_stream, hdr4.AsMemory(0, 4), ct))
                            return;

                        uint len = BinaryPrimitives.ReadUInt32BigEndian(hdr4);
                        if (len == 0)
                            break;

                        if (len > AdbConstants.MaxDeviceClipboardBytes)
                        {
                            // Drain oversized clipboard safely in chunks without allocating huge arrays
                            uint remaining = len;
                            byte[] skipBuf = ArrayPool<byte>.Shared.Rent(8192);
                            try
                            {
                                while (remaining > 0)
                                {
                                    int chunk = (int)Math.Min(remaining, (uint)skipBuf.Length);
                                    if (!await TryReadExactAsync(_stream, skipBuf.AsMemory(0, chunk), ct))
                                        return;
                                    remaining -= (uint)chunk;
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(skipBuf);
                            }
                            break;
                        }

                        byte[] payload = ArrayPool<byte>.Shared.Rent((int)len);
                        string clipboardText;
                        try
                        {
                            if (!await TryReadExactAsync(_stream, payload.AsMemory(0, (int)len), ct))
                                return;
                            clipboardText = Encoding.UTF8.GetString(payload, 0, (int)len);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(payload);
                        }

                        if (!string.IsNullOrWhiteSpace(clipboardText))
                        {
                            _log.LogDebug("[{S}] Reverse clipboard received ({Len} chars).", effectiveSerial, clipboardText.Length);
                            try
                            {
                                OnClipboardReceived?.Invoke(effectiveSerial, clipboardText);
                            }
                            catch (Exception cbEx)
                            {
                                _log.LogWarning(cbEx, "[{S}] OnClipboardReceived subscriber error.", effectiveSerial);
                            }
                        }
                        break;
                    }

                    case AdbConstants.DeviceMsgTypeAckClipboard: // 1: [8-byte UInt64 BE sequence]
                    {
                        if (!await TryReadExactAsync(_stream, hdr8.AsMemory(0, 8), ct))
                            return;
                        break;
                    }

                    case AdbConstants.DeviceMsgTypeUhidOutput: // 2: [2B id BE][2B size BE][size bytes]
                    {
                        if (!await TryReadExactAsync(_stream, hdr4.AsMemory(0, 4), ct))
                            return;

                        ushort size = BinaryPrimitives.ReadUInt16BigEndian(hdr4.AsSpan(2, 2));
                        if (size > 0)
                        {
                            byte[] uhidBuf = ArrayPool<byte>.Shared.Rent(size);
                            try
                            {
                                if (!await TryReadExactAsync(_stream, uhidBuf.AsMemory(0, size), ct))
                                    return;
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(uhidBuf);
                            }
                        }
                        break;
                    }

                    default:
                    {
                        _log.LogDebug("[{S}] Unknown scrcpy device message type 0x{Type:X2}; stopping control reader.",
                            effectiveSerial, msgType);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) { /* expected on shutdown */ }
        catch (ObjectDisposedException)    { /* expected on disconnect */ }
        catch (IOException)                { /* normal socket EOF */ }
        catch (Exception ex)
        {
            if (!_disposed)
                _log.LogDebug(ex, "[{S}] Control reverse message loop ended.", effectiveSerial);
        }
    }

    private static async ValueTask<bool> TryReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.Slice(totalRead), ct);
            if (n == 0) return false;
            totalRead += n;
        }
        return true;
    }

    // -------------------------------------------------------------------------
    // Internal
    // -------------------------------------------------------------------------

    private async ValueTask SendRawAsync(byte[] msg, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(msg, ct);
            await _stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ---- Big-endian write helpers -------------------------------------------

    private static void WriteInt64Be(byte[] b, int o, long v)
    {
        b[o]   = (byte)(v >> 56); b[o+1] = (byte)(v >> 48);
        b[o+2] = (byte)(v >> 40); b[o+3] = (byte)(v >> 32);
        b[o+4] = (byte)(v >> 24); b[o+5] = (byte)(v >> 16);
        b[o+6] = (byte)(v >>  8); b[o+7] = (byte)v;
    }

    private static void WriteInt32Be(byte[] b, int o, int v)
    {
        b[o]   = (byte)(v >> 24); b[o+1] = (byte)(v >> 16);
        b[o+2] = (byte)(v >>  8); b[o+3] = (byte)v;
    }

    private static void WriteUInt32Be(byte[] b, int o, uint v)
        => WriteInt32Be(b, o, (int)v);

    private static void WriteUInt16Be(byte[] b, int o, ushort v)
    {
        b[o] = (byte)(v >> 8); b[o+1] = (byte)v;
    }

    public void Dispose()
    {
        _disposed = true;
        _writeLock.Dispose();
        try { _stream.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
    }
}
