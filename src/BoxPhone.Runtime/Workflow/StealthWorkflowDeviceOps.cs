// ===========================================================================
// BoxPhone.Runtime.Workflow — StealthWorkflowDeviceOps
// Runs entirely in BoxPhone.Runtime (decoupled from Server) and routes all
// touch, swipe, key and Unicode text input through scrcpy + HumanizerEngine,
// NEVER calling `adb shell input tap/swipe/text`.
// ===========================================================================
namespace BoxPhone.Runtime.Workflow;

/// <summary>
/// Thin transport bridge implemented by the hosting layer (Server / Harness)
/// delegating to scrcpy control sockets + ADB shell + HardKillSwitch + ProxyPin.
/// </summary>
public interface IWorkflowTransportBridge
{
    ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct);
    ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct);
    ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct);
    ValueTask InjectTouchAsync(string serial, HardwareTouch touch, CancellationToken ct);
    ValueTask InjectKeyAsync(string serial, HardwareKey key, CancellationToken ct);
    ValueTask SetClipboardAndPasteAsync(string serial, string text, ulong sequence, CancellationToken ct);
    ValueTask SendTextAsync(string serial, string text, CancellationToken ct)
        => SetClipboardAndPasteAsync(serial, text, (ulong)Random.Shared.NextInt64(1, long.MaxValue), ct);
    bool IsNetworkLocked(string serial);
    IDisposable PinProxyForCriticalSection(string serial) => NullPinLease.Instance;
}

public sealed class StealthWorkflowDeviceOps : IWorkflowDeviceOps
{
    private readonly IHumanizerEngine        _humanizer;
    private readonly IWorkflowTransportBridge _bridge;

    public StealthWorkflowDeviceOps(IHumanizerEngine humanizer, IWorkflowTransportBridge bridge)
    {
        _humanizer = humanizer ?? throw new ArgumentNullException(nameof(humanizer));
        _bridge    = bridge    ?? throw new ArgumentNullException(nameof(bridge));
    }

    public ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct)
        => _bridge.ShellAsync(serial, command, ct);

    public ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct)
        => _bridge.DumpUiXmlAsync(serial, ct);

    public ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct)
        => _bridge.GetDeviceSizeAsync(serial, ct);

    public ValueTask InjectTouchAsync(string serial, HardwareTouch touch, CancellationToken ct)
        => _bridge.InjectTouchAsync(serial, touch, ct);

    public ValueTask InjectKeyAsync(string serial, HardwareKey key, CancellationToken ct)
        => _bridge.InjectKeyAsync(serial, key, ct);

    public bool IsNetworkLocked(string serial)
        => _bridge.IsNetworkLocked(serial);

    public IDisposable PinProxyForCriticalSection(string serial)
        => _bridge.PinProxyForCriticalSection(serial);

    public ValueTask InputTextAsync(string serial, string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
            return ValueTask.CompletedTask;

        foreach (char c in text)
        {
            if (c < 0x20 || c > 0x7E)
                return InputUnicodeTextAsync(serial, text, ct);
        }

        return _bridge.SendTextAsync(serial, text, ct);
    }

    public async ValueTask InputUnicodeTextAsync(string serial, string vietnameseText, CancellationToken ct)
    {
        ulong seq = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
        await _bridge.SetClipboardAndPasteAsync(serial, vietnameseText, seq, ct);
    }

    public async Task TapAsync(string serial, int x, int y, int screenW, int screenH, CancellationToken ct)
    {
        float nx = Math.Clamp(x / (float)Math.Max(1, screenW), 0f, 1f);
        float ny = Math.Clamp(y / (float)Math.Max(1, screenH), 0f, 1f);
        var bbox = new RectangleF(Math.Max(0f, nx - 0.01f), Math.Max(0f, ny - 0.008f), 0.02f, 0.016f);
        HardwareTouch down = _humanizer.SampleTouchPoint(bbox);

        int pressure = NextHumanPressureRaw();
        var beginTouch = down with
        {
            NormX       = Math.Clamp(down.NormX, 0f, 1f),
            NormY       = Math.Clamp(down.NormY, 0f, 1f),
            PressureRaw = pressure,
            Phase       = TouchPhase.Begin
        };
        await _bridge.InjectTouchAsync(serial, beginTouch, ct);

        HardwareTouch lastTouch = beginTouch;
        bool released = false;
        try
        {
            TimeSpan totalHold = _humanizer.SampleHoldDuration();
            double split       = 0.42 + Random.Shared.NextDouble() * 0.24;
            TimeSpan firstHalf = TimeSpan.FromMilliseconds(totalHold.TotalMilliseconds * split);
            TimeSpan secondHalf = totalHold - firstHalf;

            await Task.Delay(firstHalf, ct);

            float dx = (float)((Random.Shared.NextDouble() - 0.5) * 0.0032);
            float dy = (float)((Random.Shared.NextDouble() - 0.5) * 0.0022);
            int driftPressure = Math.Clamp(beginTouch.PressureRaw + Random.Shared.Next(-12, 13), 100, 180);
            var moveTouch = beginTouch with
            {
                NormX       = Math.Clamp(beginTouch.NormX + dx, 0f, 1f),
                NormY       = Math.Clamp(beginTouch.NormY + dy, 0f, 1f),
                PressureRaw = driftPressure,
                Phase       = TouchPhase.Move
            };
            await _bridge.InjectTouchAsync(serial, moveTouch, ct);
            lastTouch = moveTouch;

            if (secondHalf > TimeSpan.Zero)
                await Task.Delay(secondHalf, ct);

            await _bridge.InjectTouchAsync(serial, lastTouch with
            {
                PressureRaw = 0,
                Phase       = TouchPhase.End
            }, ct);
            released = true;
        }
        finally
        {
            if (!released)
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await _bridge.InjectTouchAsync(serial, lastTouch with
                    {
                        PressureRaw = 0,
                        Phase       = TouchPhase.End
                    }, cleanupCts.Token);
                }
                catch { /* best-effort finger release */ }
            }
        }
    }

    public async Task SwipeAsync(string serial, int x1, int y1, int x2, int y2, int screenW, int screenH, CancellationToken ct)
    {
        float w = Math.Max(1, screenW);
        float h = Math.Max(1, screenH);
        var from = new PointF(Math.Clamp(x1 / w, 0f, 1f), Math.Clamp(y1 / h, 0f, 1f));
        var to   = new PointF(Math.Clamp(x2 / w, 0f, 1f), Math.Clamp(y2 / h, 0f, 1f));

        IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)> path =
            _humanizer.SampleSwipeSequence(from, to, SwipeProfile.Default);

        HardwareTouch? activeTouch = null;
        try
        {
            foreach (var (touch, delay) in path)
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                int pressure = touch.Phase == TouchPhase.End ? 0 : NextHumanPressureRaw();
                var normalized = touch with
                {
                    NormX       = Math.Clamp(touch.NormX, 0f, 1f),
                    NormY       = Math.Clamp(touch.NormY, 0f, 1f),
                    PressureRaw = pressure
                };
                await _bridge.InjectTouchAsync(serial, normalized, ct);
                activeTouch = normalized.Phase == TouchPhase.End ? null : normalized;
            }
        }
        finally
        {
            if (activeTouch is { } dangling)
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await _bridge.InjectTouchAsync(serial, dangling with
                    {
                        PressureRaw = 0,
                        Phase       = TouchPhase.End
                    }, cleanupCts.Token);
                }
                catch { /* best-effort finger release */ }
            }
        }
    }

    private static int NextHumanPressureRaw()
    {
        double f = 0.45 + Random.Shared.NextDouble() * 0.22; // 0.45 .. 0.67
        return Math.Clamp((int)Math.Round(f * 255.0), 100, 180);
    }
}
