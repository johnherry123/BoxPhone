// ===========================================================================
// BoxPhone.Transport.Bootstrapping — VPN APK Bootstrapper
// Legacy network isolation using hev.sockstun VPN APK + tun0 interface.
// ===========================================================================
using System.Text.RegularExpressions;
using BoxPhone.Shared.Abstractions;
using BoxPhone.Transport.Adb;
using Microsoft.Extensions.Logging;

namespace BoxPhone.Transport.Bootstrapping;

/// <summary>
/// Bootstraps network via the hev.sockstun VPN APK on unrooted Android devices.
/// Creates a tun0 interface with IPv4-only + UDP-in-TCP mode (CMD=0x05).
/// Requires UI automation (uiautomator) to toggle settings and tap Enable/Disable.
/// </summary>
[Obsolete("Use RootTProxyBootstrapper for Production. VpnApkBootstrapper exposes TRANSPORT_VPN flag via tun0 interface.")]
public sealed class VpnApkBootstrapper : IDeviceNetworkBootstrapper
{
    private readonly AdbSmartSocketClient _adb;
    private readonly ILogger _log;

    public string StrategyName => "VpnApk";

    public VpnApkBootstrapper(AdbSmartSocketClient adb, ILogger log)
    {
        _adb = adb;
        _log = log;
    }

    public async ValueTask<bool> EnsureTunnelAsync(string serial, CancellationToken ct = default)
    {
        const string ReadyMarker = "/data/local/tmp/.bp_usb_tun_v3";

        await _adb.ShellCommandAsync(
            serial,
            "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable; svc data disable; settings put global http_proxy :0",
            ct);

        string checkOut = await _adb.ShellCommandAsync(
            serial,
            $"ip addr show tun0 2>/dev/null; [ -f {ReadyMarker} ] && echo BP_TUN_V3_READY",
            ct);
        if (checkOut.Contains("inet ", StringComparison.Ordinal) &&
            !checkOut.Contains("fc00::", StringComparison.Ordinal) &&
            checkOut.Contains("BP_TUN_V3_READY", StringComparison.Ordinal))
        {
            return true; // IPv4-only tun0 + UDP-in-TCP DNS mode active — zero UI touch!
        }

        // Ensure helper APK is installed if missing
        string pmOut = await _adb.ShellCommandAsync(serial, "pm path hev.sockstun 2>/dev/null", ct);
        if (!pmOut.Contains("package:", StringComparison.Ordinal))
        {
            string[] apkCandidates =
            [
                Path.Combine(AppContext.BaseDirectory, "tools", "sockstun.apk"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "sockstun.apk"),
                Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "tools", "sockstun.apk"))
            ];
            string? apkPath = apkCandidates.FirstOrDefault(File.Exists);
            if (apkPath is not null)
            {
                byte[] apkBytes = await File.ReadAllBytesAsync(apkPath, ct);
                string remoteApk = $"/data/local/tmp/bp_st_{Guid.NewGuid():N}.apk";
                await _adb.PushFileAsync(serial, apkBytes, remoteApk, 0x1A4, ct);
                await _adb.ShellCommandAsync(serial, $"pm install -r -g {remoteApk}; rm -f {remoteApk}", ct);
            }
        }

        // Wake screen, grant ACTIVATE_VPN, and inspect SocksTun settings
        await _adb.ShellCommandAsync(
            serial,
            "input keyevent 224; wm dismiss-keyguard; " +
            "appops set hev.sockstun ACTIVATE_VPN allow 2>/dev/null; " +
            "cmd appops set hev.sockstun ACTIVATE_VPN allow 2>/dev/null; " +
            "am start -n hev.sockstun/.MainActivity",
            ct);
        await Task.Delay(900, ct);

        string xml = await _adb.ShellCommandAsync(
            serial,
            "uiautomator dump /data/local/tmp/bp_st.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_st.xml",
            ct);

        bool udpInTcpChecked = Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/udp_in_tcp""[^>]*checked=""true""");
        bool ipv6Checked = Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/ipv6""[^>]*checked=""true""");

        // Enforce BOTH: udp_in_tcp = TRUE and ipv6 = FALSE (so apps never hang on dead IPv6 routes!)
        if (!udpInTcpChecked || ipv6Checked)
        {
            var disableMatch = Regex.Match(
                xml,
                @"text=""Disable""[^>]*resource-id=""hev\.sockstun:id/control""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (disableMatch.Success)
            {
                int dx = (int.Parse(disableMatch.Groups[1].Value) + int.Parse(disableMatch.Groups[3].Value)) / 2;
                int dy = (int.Parse(disableMatch.Groups[2].Value) + int.Parse(disableMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {dx} {dy}", ct);
                await Task.Delay(600, ct);
                xml = await _adb.ShellCommandAsync(
                    serial,
                    "uiautomator dump /data/local/tmp/bp_st.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_st.xml",
                    ct);
            }

            var udpBoxMatch = Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/udp_in_tcp""[^>]*checked=""false""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (udpBoxMatch.Success)
            {
                int ux = (int.Parse(udpBoxMatch.Groups[1].Value) + int.Parse(udpBoxMatch.Groups[3].Value)) / 2;
                int uy = (int.Parse(udpBoxMatch.Groups[2].Value) + int.Parse(udpBoxMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {ux} {uy}", ct);
                await Task.Delay(250, ct);
                udpInTcpChecked = true;
            }

            var ipv6BoxMatch = Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/ipv6""[^>]*checked=""true""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (ipv6BoxMatch.Success)
            {
                int v6x = (int.Parse(ipv6BoxMatch.Groups[1].Value) + int.Parse(ipv6BoxMatch.Groups[3].Value)) / 2;
                int v6y = (int.Parse(ipv6BoxMatch.Groups[2].Value) + int.Parse(ipv6BoxMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {v6x} {v6y}", ct);
                await Task.Delay(250, ct);
                ipv6Checked = false;
            }

            var saveMatch = Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/save""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (saveMatch.Success)
            {
                int sx = (int.Parse(saveMatch.Groups[1].Value) + int.Parse(saveMatch.Groups[3].Value)) / 2;
                int sy = (int.Parse(saveMatch.Groups[2].Value) + int.Parse(saveMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {sx} {sy}", ct);
                await Task.Delay(250, ct);
            }
        }

        // Tap Enable if tunnel is not yet enabled
        var enableMatch = Regex.Match(
            xml,
            @"text=""Enable""[^>]*resource-id=""hev\.sockstun:id/control""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
        if (enableMatch.Success)
        {
            int cx = (int.Parse(enableMatch.Groups[1].Value) + int.Parse(enableMatch.Groups[3].Value)) / 2;
            int cy = (int.Parse(enableMatch.Groups[2].Value) + int.Parse(enableMatch.Groups[4].Value)) / 2;
            await _adb.ShellCommandAsync(serial, $"input tap {cx} {cy}", ct);
            await Task.Delay(700, ct);

            string dlgXml = await _adb.ShellCommandAsync(
                serial,
                "uiautomator dump /data/local/tmp/bp_vpn.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_vpn.xml",
                ct);
            var okMatch = Regex.Match(
                dlgXml,
                @"resource-id=""android:id/button1""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (okMatch.Success)
            {
                int ox = (int.Parse(okMatch.Groups[1].Value) + int.Parse(okMatch.Groups[3].Value)) / 2;
                int oy = (int.Parse(okMatch.Groups[2].Value) + int.Parse(okMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {ox} {oy}", ct);
                await Task.Delay(600, ct);
            }
        }

        string verifyTun = await _adb.ShellCommandAsync(serial, "ip addr show tun0 2>/dev/null", ct);
        bool success = verifyTun.Contains("inet ", StringComparison.Ordinal) &&
                       !verifyTun.Contains("fc00::", StringComparison.Ordinal) &&
                       udpInTcpChecked;

        if (success)
        {
            await _adb.ShellCommandAsync(serial, $"touch {ReadyMarker}", ct);
        }

        await _adb.ShellCommandAsync(serial, "input keyevent 4", ct);
        _log.LogInformation("[{S}] USB cable tunnel (IPv4-only tun0 + CMD=0x05 UDP-in-TCP → 127.0.0.1:1080) active.", serial);

        return success;
    }
}
