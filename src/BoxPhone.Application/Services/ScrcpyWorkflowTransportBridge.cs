// ===========================================================================
// BoxPhone.Server.Services — ScrcpyWorkflowTransportBridge
// Connects Runtime's StealthWorkflowDeviceOps to ScrcpyControlSocket, ADB & HardKillSwitch.
// ===========================================================================
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Runtime.Workflow;

namespace BoxPhone.Application.Services;

public sealed partial class ScrcpyWorkflowTransportBridge(
    HardKillSwitch        killSwitch,
    IUpstreamProxyFactory proxyFactory) : IWorkflowTransportBridge
{
    private readonly ConcurrentDictionary<string, (int W, int H)> _sizes = new(StringComparer.OrdinalIgnoreCase);

    private static Android.Adb.AdbSmartSocketClient Adb =>
        ScrcpyControlRegistry.SharedAdb ?? throw new InvalidOperationException("ADB chưa sẵn sàng.");

    private static Android.Scrcpy.ScrcpyControlSocket Control(string serial) =>
        ScrcpyControlRegistry.TryGet(serial, out var c) && c is not null
            ? c
            : throw new InvalidOperationException($"[{serial}] Chưa có kênh điều khiển scrcpy.");

    public bool IsNetworkLocked(string serial) => killSwitch.GetState(serial) == KillSwitchState.Active;

    public IDisposable PinProxyForCriticalSection(string serial)
        => proxyFactory.Create(serial).PinForCriticalWorkflow();

    public ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct)
        => Adb.ShellCommandAsync(serial, command, ct);

    public async ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct)
    {
        string xml = await Adb.ShellCommandAsync(serial, "uiautomator dump /dev/stdout 2>/dev/null", ct);
        if (xml.Contains("<hierarchy", StringComparison.OrdinalIgnoreCase)) return xml;

        string safeSerial = new string(serial.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        if (string.IsNullOrEmpty(safeSerial)) safeSerial = "dev";
        string file = $"/data/local/tmp/bp_wf_{safeSerial}.xml";
        return await Adb.ShellCommandAsync(serial,
            $"rm -f {file}; uiautomator dump {file} >/dev/null 2>&1 && cat {file}; rm -f {file}", ct);
    }

    [GeneratedRegex(@"(\d{3,5})x(\d{3,5})", RegexOptions.CultureInvariant)]
    private static partial Regex SizeRegex();

    public async ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct)
    {
        var live = ScrcpyControlRegistry.GetScreenSize(serial);
        if (live.Width > 0 && live.Height > 0) return live;
        if (_sizes.TryGetValue(serial, out var cached)) return cached;

        string wm = await Adb.ShellCommandAsync(serial, "wm size", ct);
        string? line = wm.Split('\n').LastOrDefault(l => l.Contains("size", StringComparison.OrdinalIgnoreCase));
        var m = line is null ? Match.Empty : SizeRegex().Match(line);
        if (!m.Success) return (0, 0);

        var size = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        if (size.Item1 > 0 && size.Item2 > 0)
            _sizes[serial] = size;
        return size;
    }

    public ValueTask InjectTouchAsync(string serial, HardwareTouch touch, CancellationToken ct)
    {
        var (w, h) = ScrcpyControlRegistry.GetScreenSize(serial);
        return Control(serial).InjectTouchAsync(touch, w, h, ct);
    }

    public ValueTask InjectKeyAsync(string serial, HardwareKey key, CancellationToken ct)
        => Control(serial).InjectKeyAsync(key, ct);

    public ValueTask SetClipboardAndPasteAsync(string serial, string text, ulong sequence, CancellationToken ct)
        => Control(serial).SetClipboardAsync(text, paste: true, ct: ct, sequence: sequence);

    public ValueTask SendTextAsync(string serial, string text, CancellationToken ct)
        => Control(serial).SendTextSmartAsync(text, ct);
}
