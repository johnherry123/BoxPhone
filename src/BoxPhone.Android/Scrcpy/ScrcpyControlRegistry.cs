// ===========================================================================
// BoxPhone.Server.Services — ScrcpyControlRegistry & ScrcpyHardwareInputSink
// ===========================================================================
using System.Collections.Concurrent;
using BoxPhone.Android.Adb;

namespace BoxPhone.Android.Scrcpy;

/// <summary>
/// Live registry of active scrcpy control sockets, ADB client, and pending USB devices.
/// </summary>
public static class ScrcpyControlRegistry
{
    private static readonly ConcurrentDictionary<string, ScrcpyControlSocket> _controls = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Action<string, string>> _clipboardHandlers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Func<(int Width, int Height)>> _screenSizes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> _pendingUsb = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock _regLock = new();
    private static AdbSmartSocketClient? _sharedAdb;

    /// <summary>
    /// Global event fired when any registered phone copies text to its clipboard (<c>serial, text</c>).
    /// </summary>
    public static event Action<string, string>? OnClipboardReceived;

    public static void SetSharedAdb(AdbSmartSocketClient adb) => _sharedAdb = adb;
    public static AdbSmartSocketClient? SharedAdb => _sharedAdb;

    public static void Register(string serial, ScrcpyControlSocket control, Func<(int Width, int Height)>? getScreenSize = null)
    {
        lock (_regLock)
        {
            UnregisterCore(serial);

            Action<string, string> handler = (s, text) =>
                OnClipboardReceived?.Invoke(string.IsNullOrWhiteSpace(s) ? serial : s, text);

            control.OnClipboardReceived += handler;
            _clipboardHandlers[serial] = handler;
            _controls[serial] = control;
            if (getScreenSize is not null) _screenSizes[serial] = getScreenSize;
        }
    }

    public static void Unregister(string serial)
    {
        lock (_regLock)
        {
            UnregisterCore(serial);
        }
    }

    private static void UnregisterCore(string serial)
    {
        if (_controls.TryRemove(serial, out var oldControl) &&
            _clipboardHandlers.TryRemove(serial, out var oldHandler))
        {
            oldControl.OnClipboardReceived -= oldHandler;
        }
        _screenSizes.TryRemove(serial, out _);
    }

    public static bool TryGet(string serial, out ScrcpyControlSocket? control) => _controls.TryGetValue(serial, out control);

    public static (int Width, int Height) GetScreenSize(string serial)
        => _screenSizes.TryGetValue(serial, out var fn) ? fn() : (440, 960);

    public static void UpdatePendingUsb(IEnumerable<(string Serial, string State)> allDevices)
    {
        _pendingUsb.Clear();
        foreach (var (serial, state) in allDevices)
        {
            if (!string.Equals(state, "device", StringComparison.OrdinalIgnoreCase))
                _pendingUsb[serial] = state;
        }
    }

    public static IReadOnlyList<object> GetPendingUsb()
        => _pendingUsb.Select(kv => (object)new { serial = kv.Key, state = kv.Value }).ToList();
}

public sealed class ScrcpyHardwareInputSink(
    Func<ScrcpyControlSocket> getControl,
    Func<(int Width, int Height)> getDimensions) : IHardwareInputSink
{
    public ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default)
    {
        var (w, h) = getDimensions();
        return getControl().InjectTouchAsync(touch, w, h, ct);
    }

    public ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default)
        => getControl().InjectKeyAsync(key, ct);
}
