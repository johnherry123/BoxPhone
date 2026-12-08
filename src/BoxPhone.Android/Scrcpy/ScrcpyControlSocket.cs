// ===========================================================================
// BoxPhone.Android.Scrcpy — Control Socket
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
using BoxPhone.Android.Adb;
namespace BoxPhone.Android.Scrcpy;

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
    private readonly SemaphoreSlim _writeLock        = new(1, 1);
    private readonly SemaphoreSlim _uhidInitLock     = new(1, 1);
    private readonly SemaphoreSlim _textSequenceLock = new(1, 1);
    private readonly Lock          _touchStateLock = new();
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

    // Physical I2C touch digitizer (id=1) & Linux kernel hardware key controller (id=2).
    // Uses BUS_I2C (0x0018 in patched scrcpy-server.jar) + non-zero VID/PID so /proc/bus/input/devices
    // and dumpsys input match genuine Android hardware with INPUT_PROP_DIRECT (zero FLAG_IS_GENERATED_EVENT).
    private const ushort UhidDeviceId   = 1;
    private const ushort UhidKeyboardId = 2;

    private readonly UhidHardwareProfile _uhidProfile;
    private volatile bool  _uhidCreated;
    private volatile bool  _uhidKeyboardCreated;
    private float          _currentTouchPressure = 0.55f;

    public UhidHardwareProfile UhidProfile => _uhidProfile;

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

        lock (_touchStateLock)
        {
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
    }

    public string Serial => _serial;

    public ScrcpyControlSocket(Socket socket, NetworkStream stream, ILogger log)
        : this(socket, (Stream)stream, log, string.Empty, null)
    {
    }

    public ScrcpyControlSocket(
        Socket? socket,
        Stream stream,
        ILogger log,
        string serial = "",
        UhidHardwareProfile? uhidProfile = null)
    {
        _socket      = socket;
        _stream      = stream ?? throw new ArgumentNullException(nameof(stream));
        _log         = log ?? throw new ArgumentNullException(nameof(log));
        _serial      = serial ?? string.Empty;
        _uhidProfile = uhidProfile ?? UhidHardwareProfile.Default;
    }

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates the UHID virtual touchscreen device on the phone via /dev/uhid.
    /// Matches scrcpy 5.0.1 ControlMessageReader.parseUhidCreate bytecode:
    ///   [1]  type = 12 (MsgUhidCreate)
    ///   [2]  id (ushort BE) = 1
    ///   [2]  vendorId (ushort BE)
    ///   [2]  productId (ushort BE)
    ///   [1]  name length (uint8)
    ///   [N]  name (UTF-8)
    ///   [2]  descriptor length (ushort BE)
    ///   [M]  HID report descriptor bytes
    /// </summary>
    public async ValueTask CreateUhidDeviceAsync(CancellationToken ct = default)
    {
        if (_uhidCreated) return;
        await _uhidInitLock.WaitAsync(ct);
        try
        {
            if (_uhidCreated) return;

            byte[] name = Encoding.UTF8.GetBytes(_uhidProfile.TouchName);
            byte[] msg  = BuildUhidCreateMessage(
                UhidDeviceId,
                _uhidProfile.TouchVendorId,
                _uhidProfile.TouchProductId,
                name,
                AdbConstants.UhidTouchscreenDescriptor);
            await SendRawAsync(msg, ct);

            _uhidCreated = true;
            _log.LogDebug("scrcpy UHID touchscreen (id=1, name={Name}, vid=0x{Vid:X4}, pid=0x{Pid:X4}, bus=0x{Bus:X4}) created.",
                _uhidProfile.TouchName, _uhidProfile.TouchVendorId, _uhidProfile.TouchProductId, _uhidProfile.BusType);
        }
        finally
        {
            _uhidInitLock.Release();
        }
    }

    private async ValueTask EnsureUhidKeyboardCreatedAsync(CancellationToken ct = default)
    {
        if (_uhidKeyboardCreated) return;
        await _uhidInitLock.WaitAsync(ct);
        try
        {
            if (_uhidKeyboardCreated) return;

            byte[] name  = Encoding.UTF8.GetBytes(_uhidProfile.KeyboardName);
            byte[] kbMsg = BuildUhidCreateMessage(
                UhidKeyboardId,
                _uhidProfile.KeyboardVendorId,
                _uhidProfile.KeyboardProductId,
                name,
                AdbConstants.UhidKeyboardDescriptor);
            await SendRawAsync(kbMsg, ct);

            _uhidKeyboardCreated = true;
            _log.LogDebug("scrcpy UHID keyboard (id=2, name={Name}, vid=0x{Vid:X4}, pid=0x{Pid:X4}, bus=0x{Bus:X4}) created lazily.",
                _uhidProfile.KeyboardName, _uhidProfile.KeyboardVendorId, _uhidProfile.KeyboardProductId, _uhidProfile.BusType);
        }
        finally
        {
            _uhidInitLock.Release();
        }
    }

    private static byte[] BuildUhidCreateMessage(
        ushort deviceId, ushort vendorId, ushort productId, byte[] name, byte[] descriptor)
    {
        int totalLen = 1 + 2 + 2 + 2 + 1 + name.Length + 2 + descriptor.Length;
        byte[] msg   = new byte[totalLen];
        int i        = 0;

        msg[i++] = AdbConstants.MsgUhidCreate;
        WriteUInt16Be(msg, i, deviceId);  i += 2;
        WriteUInt16Be(msg, i, vendorId);  i += 2;
        WriteUInt16Be(msg, i, productId); i += 2;
        msg[i++] = (byte)name.Length;
        name.CopyTo(msg, i);              i += name.Length;
        WriteUInt16Be(msg, i, (ushort)descriptor.Length); i += 2;
        descriptor.CopyTo(msg, i);
        return msg;
    }

    /// <summary>
    /// Injects a touch event using UHID_INPUT (type=13) 8-byte Multi-Touch HID report.
    /// Produces real /dev/input/eventX hardware events via hid-multitouch (INPUT_PROP_DIRECT,
    /// deviceId &gt; 0, TouchInputMapper mode = DIRECT, zero FLAG_IS_GENERATED_EVENT).
    /// </summary>
    private ushort _lastUhidX = 16383;
    private ushort _lastUhidY = 16383;

    public async ValueTask InjectTouchViaUhidAsync(HardwareTouch touch,
                                                    int screenWidth, int screenHeight,
                                                    CancellationToken ct = default)
    {
        if (!float.IsFinite(touch.NormX) || !float.IsFinite(touch.NormY))
            return;

        if (!_uhidCreated)
            await CreateUhidDeviceAsync(ct);

        byte   flags = touch.Phase == TouchPhase.End ? (byte)0x00 : (byte)0x01; // bit0=TipSwitch
        byte   contactId = (byte)Math.Clamp(touch.SlotId, 0, 9);
        float  clampedX = Math.Clamp(touch.NormX, 0f, 1f);
        float  clampedY = Math.Clamp(touch.NormY, 0f, 1f);
        ushort absX     = (ushort)Math.Clamp((int)MathF.Round(clampedX * 32767f), 0, 32767);
        ushort absY     = (ushort)Math.Clamp((int)MathF.Round(clampedY * 32767f), 0, 32767);
        lock (_touchStateLock)
        {
            if (touch.Phase == TouchPhase.End && absX == 0 && absY == 0)
            {
                absX = _lastUhidX;
                absY = _lastUhidY;
            }
            else
            {
                _lastUhidX = absX;
                _lastUhidY = absY;
            }
        }
        byte pressure = ResolveTouchPressureByte(touch);

        const int reportSize = 8;
        byte[] msg = new byte[1 + 2 + 2 + reportSize];
        msg[0]  = AdbConstants.MsgUhidInput;
        WriteUInt16Be(msg, 1, UhidDeviceId);
        WriteUInt16Be(msg, 3, reportSize);
        msg[5]  = flags;
        msg[6]  = contactId;
        msg[7]  = pressure;
        msg[8]  = (byte)(absX & 0xFF);
        msg[9]  = (byte)(absX >> 8);
        msg[10] = (byte)(absY & 0xFF);
        msg[11] = (byte)(absY >> 8);
        msg[12] = 1; // Contact Count

        await SendRawAsync(msg, ct);
    }

    private byte ResolveTouchPressureByte(HardwareTouch touch)
    {
        if (touch.Phase == TouchPhase.End) return 0;
        if (touch.PressureRaw > 0) return (byte)Math.Clamp(touch.PressureRaw, 1, 255);
        return (byte)Math.Clamp((int)MathF.Round(NextTouchPressureFloat(touch.Phase) * 255f), 1, 255);
    }

    public async ValueTask InjectTouchAsync(HardwareTouch touch,
                                             int screenWidth, int screenHeight,
                                             CancellationToken ct = default)
    {
        if (!float.IsFinite(touch.NormX) || !float.IsFinite(touch.NormY))
            return;

        screenWidth  = Math.Max(1, screenWidth);
        screenHeight = Math.Max(1, screenHeight);

        if (!_uhidCreated)
            await CreateUhidDeviceAsync(ct);

        if (_uhidCreated)
        {
            await InjectTouchViaUhidAsync(touch, screenWidth, screenHeight, ct);
            return;
        }

        // SC_CONTROL_MSG_TYPE_INJECT_TOUCH_EVENT (type=2) — 32 bytes total:
        int action = touch.Phase switch
        {
            TouchPhase.Begin => MotionActionDown,
            TouchPhase.Move  => MotionActionMove,
            TouchPhase.End   => MotionActionUp,
            _                => MotionActionMove
        };

        float  clampedX     = Math.Clamp(touch.NormX, 0f, 1f);
        float  clampedY     = Math.Clamp(touch.NormY, 0f, 1f);
        int    absX         = Math.Clamp((int)(clampedX * screenWidth),  0, screenWidth  - 1);
        int    absY         = Math.Clamp((int)(clampedY * screenHeight), 0, screenHeight - 1);
        ushort pressure     = touch.Phase == TouchPhase.End
                                ? (ushort)0
                                : touch.PressureRaw > 0
                                    ? (ushort)Math.Clamp((int)MathF.Round(Math.Clamp(touch.PressureRaw, 1, 255) / 255f * 65535f), 1, 65534)
                                    : (ushort)Math.Clamp((int)MathF.Round(NextTouchPressureFloat(touch.Phase) * 65535f), 1, 65534);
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
        if (TryMapAndroidKeyToHidUsage(key.KeyCode, out byte usage))
        {
            await EnsureUhidKeyboardCreatedAsync(ct);
            if (_uhidKeyboardCreated)
            {
                if (key.Action == KeyAction.Down)
                    await SendUhidKeyboardReportAsync(0, usage, ct);
                else
                    await SendUhidKeyboardReportAsync(0, 0, ct);
                return;
            }
        }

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

    private ValueTask SendUhidKeyboardReportAsync(byte modifier, byte usage, CancellationToken ct)
    {
        const int reportSize = 8;
        byte[] msg = new byte[1 + 2 + 2 + reportSize];
        msg[0] = AdbConstants.MsgUhidInput;
        WriteUInt16Be(msg, 1, UhidKeyboardId);
        WriteUInt16Be(msg, 3, reportSize);
        msg[5] = modifier;
        msg[6] = 0; // reserved
        msg[7] = usage;
        return SendRawAsync(msg, ct);
    }

    private static bool TryMapAndroidKeyToHidUsage(AndroidKeyCode code, out byte usage)
    {
        int k = (int)code;
        if (k is >= 7 and <= 15) // KEYCODE_0 (7) .. KEYCODE_8 (15)
        {
            usage = k == 7 ? (byte)0x27 : (byte)(0x1E + (k - 8));
            return true;
        }
        if (k == 16) { usage = 0x26; return true; } // KEYCODE_9
        if (k is >= 29 and <= 54) // KEYCODE_A (29) .. KEYCODE_Z (54)
        {
            usage = (byte)(0x04 + (k - 29));
            return true;
        }

        usage = k switch
        {
            66  => 0x28, // KEYCODE_ENTER
            67  => 0x2A, // KEYCODE_DEL (Backspace)
            112 => 0x4C, // KEYCODE_FORWARD_DEL (Delete)
            61  => 0x2B, // KEYCODE_TAB
            62  => 0x2C, // KEYCODE_SPACE
            111 => 0x29, // KEYCODE_ESCAPE
            19  => 0x52, // KEYCODE_DPAD_UP
            20  => 0x51, // KEYCODE_DPAD_DOWN
            21  => 0x50, // KEYCODE_DPAD_LEFT
            22  => 0x4F, // KEYCODE_DPAD_RIGHT
            _   => (byte)0
        };
        return usage != 0;
    }

    private static bool TryMapAsciiToHidUsage(char c, out byte modifier, out byte usage)
    {
        modifier = 0;
        usage    = 0;
        const byte Shift = 0x02; // Left Shift

        if (c is >= 'a' and <= 'z') { usage = (byte)(0x04 + (c - 'a')); return true; }
        if (c is >= 'A' and <= 'Z') { modifier = Shift; usage = (byte)(0x04 + (c - 'A')); return true; }
        if (c is >= '1' and <= '9') { usage = (byte)(0x1E + (c - '1')); return true; }
        if (c == '0') { usage = 0x27; return true; }

        (modifier, usage) = c switch
        {
            ' '  => ((byte)0,     (byte)0x2C),
            '\n' => ((byte)0,     (byte)0x28),
            '\t' => ((byte)0,     (byte)0x2B),
            '-'  => ((byte)0,     (byte)0x2D),
            '_'  => (Shift,       (byte)0x2D),
            '='  => ((byte)0,     (byte)0x2E),
            '+'  => (Shift,       (byte)0x2E),
            '['  => ((byte)0,     (byte)0x2F),
            '{'  => (Shift,       (byte)0x2F),
            ']'  => ((byte)0,     (byte)0x30),
            '}'  => (Shift,       (byte)0x30),
            '\\' => ((byte)0,     (byte)0x31),
            '|'  => (Shift,       (byte)0x31),
            ';'  => ((byte)0,     (byte)0x33),
            ':'  => (Shift,       (byte)0x33),
            '\'' => ((byte)0,     (byte)0x34),
            '"'  => (Shift,       (byte)0x34),
            '`'  => ((byte)0,     (byte)0x35),
            '~'  => (Shift,       (byte)0x35),
            ','  => ((byte)0,     (byte)0x36),
            '<'  => (Shift,       (byte)0x36),
            '.'  => ((byte)0,     (byte)0x37),
            '>'  => (Shift,       (byte)0x37),
            '/'  => ((byte)0,     (byte)0x38),
            '?'  => (Shift,       (byte)0x38),
            '!'  => (Shift,       (byte)0x1E),
            '@'  => (Shift,       (byte)0x1F),
            '#'  => (Shift,       (byte)0x20),
            '$'  => (Shift,       (byte)0x21),
            '%'  => (Shift,       (byte)0x22),
            '^'  => (Shift,       (byte)0x23),
            '&'  => (Shift,       (byte)0x24),
            '*'  => (Shift,       (byte)0x25),
            '('  => (Shift,       (byte)0x26),
            ')'  => (Shift,       (byte)0x27),
            _    => ((byte)0,     (byte)0)
        };
        return usage != 0;
    }

    /// <summary>Sends BACK key (down + up) — handy shortcut.</summary>
    public ValueTask PressBackAsync(CancellationToken ct = default)
        => PressKeySafeAsync(AndroidKeyCode.Back, 50, ct);

    /// <summary>Sends HOME key (down + up).</summary>
    public ValueTask PressHomeAsync(CancellationToken ct = default)
        => PressKeySafeAsync(AndroidKeyCode.Home, 50, ct);

    /// <summary>
    /// Wakes the device screen safely using KEYCODE_WAKEUP (224).
    /// No-op if the screen is already awake (unlike POWER which toggles screen off).
    /// </summary>
    public ValueTask WakeScreenAsync(CancellationToken ct = default)
        => PressKeySafeAsync((AndroidKeyCode)224, 35, ct);

    private async ValueTask PressKeySafeAsync(AndroidKeyCode keyCode, int holdMs, CancellationToken ct)
    {
        await InjectKeyAsync(new HardwareKey(keyCode, KeyAction.Down), ct);
        try
        {
            await Task.Delay(holdMs, ct);
        }
        finally
        {
            using var releaseCts = new CancellationTokenSource(1_000);
            try { await InjectKeyAsync(new HardwareKey(keyCode, KeyAction.Up), releaseCts.Token); } catch { }
        }
    }

    /// <summary>
    /// Requests scrcpy-server (5.x TYPE_RESET_VIDEO = 17) to immediately emit a fresh
    /// SPS + PPS + IDR keyframe sequence from Android MediaCodec, even on a static screen.
    /// </summary>
    public ValueTask ResetVideoAsync(CancellationToken ct = default)
        => SendRawAsync([AdbConstants.MsgResetVideo], ct);

    /// <summary>
    /// Sends text into the currently focused Android input field:
    ///   • Pure printable ASCII → lazy UHID keyboard (id=2) with human Gaussian cadence
    ///   • Unicode / Vietnamese → SC_CONTROL_MSG_TYPE_SET_CLIPBOARD with paste=true
    /// </summary>
    public async ValueTask SendTextSmartAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _textSequenceLock.WaitAsync(ct);
        try
        {
            bool isPureAscii = true;
            foreach (char c in text)
            {
                if (c < 0x20 || c > 0x7E) { isPureAscii = false; break; }
            }

            if (isPureAscii)
            {
                await EnsureUhidKeyboardCreatedAsync(ct);

                // Inject each ASCII character via /dev/uhid built-in hardware keyboard (UhidKeyboardId=2)
                // with variable Gaussian hold/inter-key cadence and natural word-boundary pauses.
                for (int idx = 0; idx < text.Length; idx++)
                {
                    char c = text[idx];
                    if (_uhidKeyboardCreated && TryMapAsciiToHidUsage(c, out byte modifier, out byte usage))
                    {
                        await SendUhidKeyboardReportAsync(modifier, usage, ct);
                        try
                        {
                            await Task.Delay(SampleGaussianInt(mean: 29, stdDev: 7, min: 16, max: 52), ct);
                        }
                        finally
                        {
                            using var releaseCts = new CancellationTokenSource(1_000);
                            try { await SendUhidKeyboardReportAsync(0, 0, releaseCts.Token); } catch { }
                        }
                    }
                    else
                    {
                        byte[] utf8 = Encoding.UTF8.GetBytes(text.Substring(idx, 1));
                        byte[] msg  = new byte[1 + 4 + utf8.Length];
                        msg[0] = 1; // SC_CONTROL_MSG_TYPE_INJECT_TEXT fallback
                        WriteInt32Be(msg, 1, utf8.Length);
                        utf8.CopyTo(msg, 5);
                        await SendRawAsync(msg, ct);
                    }

                    if (idx + 1 < text.Length)
                    {
                        int gapMs = SampleGaussianInt(mean: 88, stdDev: 24, min: 44, max: 180);
                        if (c == ' ')
                            gapMs += SampleGaussianInt(mean: 42, stdDev: 14, min: 15, max: 85);
                        await Task.Delay(gapMs, ct);
                    }
                }
            }
            else
            {
                await SetClipboardAsync(text, paste: true, ct);
            }
        }
        finally
        {
            if (!_disposed)
            {
                try { _textSequenceLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static int SampleGaussianInt(double mean, double stdDev, int min, int max)
    {
        double u1 = Math.Max(1e-12, 1.0 - Random.Shared.NextDouble());
        double u2 = 1.0 - Random.Shared.NextDouble();
        double z  = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return Math.Clamp((int)Math.Round(mean + z * stdDev), min, max);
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

    private static void WriteUInt16Be(byte[] b, int o, ushort v)
    {
        b[o] = (byte)(v >> 8); b[o+1] = (byte)v;
    }

    public void Dispose()
    {
        _disposed = true;
        _writeLock.Dispose();
        _uhidInitLock.Dispose();
        _textSequenceLock.Dispose();
        try { _stream.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
    }
}
