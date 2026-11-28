// ===========================================================================
// BoxPhone.Server.Services — AdbWorkflowDeviceOps
// Connects the WorkflowEngine to a real phone: uiautomator over ADB, taps and keys over the
// scrcpy control socket, Kill-Switch state from HardKillSwitch.
// ===========================================================================
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Runtime.Workflow;

namespace BoxPhone.Server.Services;

public sealed partial class AdbWorkflowDeviceOps(HardKillSwitch killSwitch) : IWorkflowDeviceOps
{
    private readonly ConcurrentDictionary<string, (int W, int H)> _sizes = new(StringComparer.OrdinalIgnoreCase);

    private static Transport.Adb.AdbSmartSocketClient Adb =>
        ScrcpyControlRegistry.SharedAdb ?? throw new InvalidOperationException("ADB chưa sẵn sàng.");

    private static Transport.Scrcpy.ScrcpyControlSocket Control(string serial) =>
        ScrcpyControlRegistry.TryGet(serial, out var c) && c is not null
            ? c
            : throw new InvalidOperationException($"[{serial}] Chưa có kênh điều khiển scrcpy.");

    public bool IsNetworkLocked(string serial) => killSwitch.GetState(serial) == KillSwitchState.Active;

    public ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct)
        => Adb.ShellCommandAsync(serial, command, ct);

    public async ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct)
    {
        string xml = await Adb.ShellCommandAsync(serial, "uiautomator dump /dev/stdout 2>/dev/null", ct);
        if (xml.Contains("<hierarchy", StringComparison.OrdinalIgnoreCase)) return xml;

        // Fallback for ROMs that refuse /dev/stdout
        string file = $"/data/local/tmp/bp_wf_{serial}.xml";
        return await Adb.ShellCommandAsync(serial,
            $"rm -f {file}; uiautomator dump {file} >/dev/null 2>&1 && cat {file}", ct);
    }

    [GeneratedRegex(@"(\d{3,5})x(\d{3,5})", RegexOptions.CultureInvariant)]
    private static partial Regex SizeRegex();

    public async ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct)
    {
        if (_sizes.TryGetValue(serial, out var cached)) return cached;

        string wm = await Adb.ShellCommandAsync(serial, "wm size", ct);
        // "Physical size: 1080x2340" and optionally "Override size: ..." (the override is what is on screen)
        string? line = wm.Split('\n').LastOrDefault(l => l.Contains("size", StringComparison.OrdinalIgnoreCase));
        var m = line is null ? Match.Empty : SizeRegex().Match(line);
        if (!m.Success) return (0, 0);

        var size = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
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

    public async ValueTask InputTextAsync(string serial, string text, CancellationToken ct)
    {
        bool plain = text.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or ',' or '@' or '_' or '+' or '-' or ':' or '/');
        if (plain)
        {
            await Adb.ShellCommandAsync(serial, $"input text '{text.Replace(" ", "%s")}'", ct);
            return;
        }

        // Vietnamese / symbols → clipboard + paste through scrcpy
        await Control(serial).SetClipboardAsync(text, paste: true, ct: ct);
    }
}
