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
    private const string EmbeddedUnmeteredNetJarBase64 =
        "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";

    private readonly AdbSmartSocketClient _adb;
    private readonly ILogger _log;

    public string StrategyName => "VpnApk";

    public VpnApkBootstrapper(AdbSmartSocketClient adb, ILogger log)
    {
        _adb = adb;
        _log = log;
    }

    public const string ReadyMarker = "/data/local/tmp/.bp_usb_tun_v6";
    private const string ApkInstalledMarker = "/data/local/tmp/.bp_sockstun_apk_v6";

    public const string HealthProbeCommand =
        "[ -f /data/local/tmp/.bp_usb_tun_v6 ] && echo BP_TUN_V6_READY; " +
        "echo CFG:$(settings get global bp_test_net_id 2>/dev/null); " +
        "ip addr show tun0 2>/dev/null; " +
        "ip rule list 2>/dev/null | grep -m1 tun0 | sed 's/^/RULE:/'; " +
        "dumpsys connectivity 2>/dev/null | grep -E 'type: (VPN|TEST_NETWORK)' -A 4";

    public static bool IsVpnTunnelHealthy(string? probeOutput)
    {
        if (string.IsNullOrWhiteSpace(probeOutput))
            return false;

        if (!probeOutput.Contains("BP_TUN_V6_READY", StringComparison.Ordinal))
            return false;

        if (!probeOutput.Contains("inet ", StringComparison.Ordinal) ||
            probeOutput.Contains("fc00::", StringComparison.Ordinal) ||
            !probeOutput.Contains("RULE:", StringComparison.Ordinal))
        {
            return false;
        }

        bool vpnConnected = Regex.IsMatch(
            probeOutput,
            @"type:\s*VPN[^\r\n]*state:\s*CONNECTED/CONNECTED",
            RegexOptions.CultureInvariant);
        if (!vpnConnected || !probeOutput.Contains("NOT_METERED", StringComparison.Ordinal))
            return false;

        var cfgMatch = Regex.Match(probeOutput, @"CFG:(\d+)", RegexOptions.CultureInvariant);
        var netMatch = Regex.Match(
            probeOutput,
            @"(?:network\{(\d+)\}[^\r\n]*type:\s*TEST_NETWORK[^\r\n]*state:\s*CONNECTED/CONNECTED|type:\s*TEST_NETWORK[^\r\n]*state:\s*CONNECTED/CONNECTED[^\r\n]*network\{(\d+)\})",
            RegexOptions.CultureInvariant);
        if (!cfgMatch.Success || !netMatch.Success)
            return false;

        string activeTestNetId = netMatch.Groups[1].Success ? netMatch.Groups[1].Value : netMatch.Groups[2].Value;
        return string.Equals(cfgMatch.Groups[1].Value, activeTestNetId, StringComparison.Ordinal);
    }

    public async ValueTask<bool> EnsureTunnelAsync(string serial, CancellationToken ct = default)
    {
        // Disable WiFi/4G, clear http_proxy, mark network immediately validated (captive_portal_mode=0),
        // whitelist SocksTun from MIUI/Doze killers, and ensure Google Play Services / Gmail / Play Store can use background network.
        await _adb.ShellCommandAsync(
            serial,
            "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable; svc data disable; " +
            "settings put global http_proxy :0; " +
            "settings delete global http_proxy 2>/dev/null || true; " +
            "settings delete global global_http_proxy_host 2>/dev/null || true; " +
            "settings delete global global_http_proxy_port 2>/dev/null || true; " +
            "settings put global development_settings_enabled 0 2>/dev/null || true; " +
            "settings put secure accessibility_enabled 0 2>/dev/null || true; " +
            "settings delete secure enabled_accessibility_services 2>/dev/null || true; " +
            "settings put secure icon_blacklist vpn 2>/dev/null || true; " +
            "settings put global captive_portal_mode 0; " +
            "settings put global captive_portal_detection_enabled 0 2>/dev/null; " +
            "settings put global download_manager_max_bytes_over_mobile 5368709120; " +
            "settings put global download_manager_recommended_max_bytes_over_mobile 5368709120; " +
            "cmd netpolicy set restrict-background false 2>/dev/null || true; " +
            "dumpsys deviceidle whitelist +hev.sockstun >/dev/null 2>&1 || true; " +
            "cmd appops set hev.sockstun RUN_IN_BACKGROUND allow 2>/dev/null || true; " +
            "cmd appops set hev.sockstun RUN_ANY_IN_BACKGROUND allow 2>/dev/null || true; " +
            "for pkg in com.android.vending com.google.android.gms com.google.android.gsf com.google.android.gm com.android.providers.downloads; do " +
            "pm enable $pkg >/dev/null 2>&1 || true; " +
            "uid=$(pm list packages -U $pkg 2>/dev/null | sed -n 's/.*uid:\\([0-9]*\\).*/\\1/p' | head -n1); " +
            "[ -n \"$uid\" ] && cmd netpolicy add restrict-background-whitelist $uid >/dev/null 2>&1; done",
            ct);

        string checkOut = await _adb.ShellCommandAsync(serial, HealthProbeCommand, ct);
        bool vpnHealthyBefore = IsVpnTunnelHealthy(checkOut);
        if (vpnHealthyBefore)
        {
            return true; // IPv4-only NOT_METERED Global tun0 + underlying TEST_NETWORK + UDP-in-TCP DNS mode active — zero UI touch!
        }

        // Register persistent unmetered TEST_NETWORK via UID 2000 (MANAGE_TEST_NETWORKS + NOT_VPN)
        // so TProxyService calls VpnService.setUnderlyingNetworks([net]) AFTER builder.establish(),
        // granting NOT_METERED + non-null getActiveNetworkInfo() for Gmail/GMS without triggering restrictCapabilitesForTestNetwork!
        await EnsureUnmeteredTestNetworkAsync(serial, ct);

        // Install/upgrade patched sockstun.apk (v6: post-establish VpnService.setUnderlyingNetworks) once per v6 upgrade
        string[] apkCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, "tools", "sockstun.apk"),
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "sockstun.apk"),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "tools", "sockstun.apk"))
        ];
        string? apkPath = apkCandidates.FirstOrDefault(File.Exists);
        string pmOut = await _adb.ShellCommandAsync(
            serial,
            $"[ -f {ApkInstalledMarker} ] && echo APK_V6_INSTALLED; pm path hev.sockstun 2>/dev/null",
            ct);
        bool hasPkg = pmOut.Contains("package:", StringComparison.Ordinal);
        bool hasV6Apk = pmOut.Contains("APK_V6_INSTALLED", StringComparison.Ordinal) && hasPkg;

        if (apkPath is not null && !hasV6Apk)
        {
            byte[] apkBytes = await File.ReadAllBytesAsync(apkPath, ct);
            string remoteApk = $"/data/local/tmp/bp_st_{Guid.NewGuid():N}.apk";
            await _adb.PushFileAsync(serial, apkBytes, remoteApk, 0x1A4, ct);
            await _adb.ShellCommandAsync(
                serial,
                "input keyevent 224; wm dismiss-keyguard; " +
                "settings put global development_settings_enabled 1 2>/dev/null || true; " +
                "setprop persist.security.adbinstall 1 2>/dev/null || true",
                ct);

            string installOut = await RunInstallWithMiuiDialogAcceptAsync(
                serial, $"pm install -r -g {remoteApk}", ct);
            if (!installOut.Contains("Success", StringComparison.OrdinalIgnoreCase))
            {
                installOut = await RunInstallWithMiuiDialogAcceptAsync(
                    serial, $"pm uninstall hev.sockstun >/dev/null 2>&1; pm install -r -g {remoteApk}", ct);
            }
            if (installOut.Contains("Success", StringComparison.OrdinalIgnoreCase))
            {
                await _adb.ShellCommandAsync(serial, $"touch {ApkInstalledMarker}; rm -f {remoteApk}", ct);
            }
            else
            {
                await _adb.ShellCommandAsync(serial, $"rm -f {remoteApk}", ct);
            }
        }
        else if (!hasPkg)
        {
            _log.LogWarning("[{S}] tools/sockstun.apk not found and hev.sockstun not installed.", serial);
        }

        // Wake screen, grant ACTIVATE_VPN + background exemptions, and inspect SocksTun settings
        await _adb.ShellCommandAsync(
            serial,
            "input keyevent 224; wm dismiss-keyguard; " +
            "dumpsys deviceidle whitelist +hev.sockstun >/dev/null 2>&1 || true; " +
            "appops set hev.sockstun ACTIVATE_VPN allow 2>/dev/null; " +
            "cmd appops set hev.sockstun ACTIVATE_VPN allow 2>/dev/null; " +
            "cmd appops set hev.sockstun RUN_IN_BACKGROUND allow 2>/dev/null; " +
            "cmd appops set hev.sockstun RUN_ANY_IN_BACKGROUND allow 2>/dev/null; " +
            "am start -n hev.sockstun/.MainActivity",
            ct);
        await Task.Delay(1400, ct);
        await _adb.ShellCommandAsync(serial, "input keyevent 111 2>/dev/null || true", ct);
        await Task.Delay(250, ct);

        string xml = await DumpUiXmlWithRetryAsync(serial, "/data/local/tmp/bp_st.xml", ct);

        bool udpInTcpChecked = Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/udp_in_tcp""[^>]*checked=""true""");
        bool ipv4Checked = Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/ipv4""[^>]*checked=""true""");
        bool ipv6Checked = Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/ipv6""[^>]*checked=""true""");
        bool globalChecked = Regex.IsMatch(
            xml, @"resource-id=""hev\.sockstun:id/global""[^>]*checked=""true""");

        // Re-probe live tunnel health AFTER EnsureUnmeteredTestNetwork + MainActivity launch
        // (MainActivity auto-starts TProxyService if Preferences.enable==true!)
        string liveProbe = await _adb.ShellCommandAsync(serial, $"echo BP_TUN_V6_READY; {HealthProbeCommand}", ct);
        bool vpnHealthyNow = IsVpnTunnelHealthy(liveProbe);

        // Enforce ALL FOUR: udp_in_tcp=TRUE, ipv4=TRUE, ipv6=FALSE, and global=TRUE,
        // OR bounce VPN if tun0 still does not carry healthy NOT_METERED + underlying TEST_NETWORK!
        if (!udpInTcpChecked || !ipv4Checked || ipv6Checked || !globalChecked || !vpnHealthyNow)
        {
            var disableMatch = Regex.Match(
                xml,
                @"text=""Disable""[^>]*resource-id=""hev\.sockstun:id/control""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (disableMatch.Success)
            {
                int dx = (int.Parse(disableMatch.Groups[1].Value) + int.Parse(disableMatch.Groups[3].Value)) / 2;
                int dy = (int.Parse(disableMatch.Groups[2].Value) + int.Parse(disableMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {dx} {dy}", ct);
                for (int w = 0; w < 4; w++)
                {
                    await Task.Delay(550, ct);
                    xml = await DumpUiXmlWithRetryAsync(serial, "/data/local/tmp/bp_st.xml", ct);
                    if (Regex.IsMatch(xml, @"text=""Enable""[^>]*resource-id=""hev\.sockstun:id/control"""))
                        break;
                }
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

            var ipv4BoxMatch = Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/ipv4""[^>]*checked=""false""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (ipv4BoxMatch.Success)
            {
                int v4x = (int.Parse(ipv4BoxMatch.Groups[1].Value) + int.Parse(ipv4BoxMatch.Groups[3].Value)) / 2;
                int v4y = (int.Parse(ipv4BoxMatch.Groups[2].Value) + int.Parse(ipv4BoxMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {v4x} {v4y}", ct);
                await Task.Delay(250, ct);
                ipv4Checked = true;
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

            var globalBoxMatch = Regex.Match(
                xml, @"resource-id=""hev\.sockstun:id/global""[^>]*checked=""false""[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""");
            if (globalBoxMatch.Success)
            {
                int gx = (int.Parse(globalBoxMatch.Groups[1].Value) + int.Parse(globalBoxMatch.Groups[3].Value)) / 2;
                int gy = (int.Parse(globalBoxMatch.Groups[2].Value) + int.Parse(globalBoxMatch.Groups[4].Value)) / 2;
                await _adb.ShellCommandAsync(serial, $"input tap {gx} {gy}", ct);
                await Task.Delay(250, ct);
                globalChecked = true;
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

            xml = await DumpUiXmlWithRetryAsync(serial, "/data/local/tmp/bp_st.xml", ct);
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

            string dlgXml = await DumpUiXmlWithRetryAsync(serial, "/data/local/tmp/bp_vpn.xml", ct);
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

        await Task.Delay(1000, ct);
        await _adb.ShellCommandAsync(serial, $"touch {ReadyMarker}", ct);

        string verifyProbe = await _adb.ShellCommandAsync(serial, HealthProbeCommand, ct);
        bool tunnelHealthy = IsVpnTunnelHealthy(verifyProbe);
        bool success = tunnelHealthy && udpInTcpChecked && ipv4Checked && !ipv6Checked && globalChecked;

        if (!success)
        {
            await _adb.ShellCommandAsync(serial, $"rm -f {ReadyMarker}", ct);
        }

        await _adb.ShellCommandAsync(
            serial,
            "rm -f /data/local/tmp/bp_st.xml /data/local/tmp/bp_vpn.xml; " +
            "settings put secure accessibility_enabled 0 2>/dev/null || true; " +
            "settings delete secure enabled_accessibility_services 2>/dev/null || true; " +
            "settings put global development_settings_enabled 0 2>/dev/null || true; " +
            "settings put secure icon_blacklist vpn 2>/dev/null || true; " +
            "input keyevent 4",
            ct);
        if (success)
        {
            _log.LogInformation("[{S}] USB cable tunnel (IPv4-only NOT_METERED tun0 + CMD=0x05 UDP-in-TCP → 127.0.0.1:1080) active.", serial);
        }

        return success;
    }

    private async ValueTask EnsureUnmeteredTestNetworkAsync(string serial, CancellationToken ct)
    {
        try
        {
            string probe = await _adb.ShellCommandAsync(
                serial,
                "echo CFG:$(settings get global bp_test_net_id 2>/dev/null); dumpsys connectivity 2>/dev/null | grep 'type: TEST_NETWORK'",
                ct);
            var cfgMatch = Regex.Match(probe, @"CFG:(\d+)");
            var netMatch = Regex.Match(probe, @"type:\s*TEST_NETWORK.*state:\s*CONNECTED/CONNECTED.*network\{(\d+)\}");
            if (cfgMatch.Success && netMatch.Success &&
                string.Equals(cfgMatch.Groups[1].Value, netMatch.Groups[1].Value, StringComparison.Ordinal))
            {
                return;
            }

            string[] jarCandidates =
            [
                Path.Combine(AppContext.BaseDirectory, "tools", "bp_unmetered_net.jar"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "bp_unmetered_net.jar"),
                Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "tools", "bp_unmetered_net.jar"))
            ];
            string? jarPath = jarCandidates.FirstOrDefault(File.Exists);
            byte[] jarBytes = jarPath is not null
                ? await File.ReadAllBytesAsync(jarPath, ct)
                : Convert.FromBase64String(EmbeddedUnmeteredNetJarBase64);

            const string RemoteJar = "/data/local/tmp/.bp_unmetered_net.jar";
            await _adb.PushFileAsync(serial, jarBytes, RemoteJar, 0x1A4, ct);

            await _adb.ShellCommandAsync(serial, BuildCleanupUnmeteredTestNetCommand(), ct);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _adb.ShellCommandAsync(serial, BuildStartUnmeteredTestNetCommand(RemoteJar), CancellationToken.None);
                }
                catch { /* detached daemon holds shell fd until killed */ }
            });

            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(400, ct);
                string logOut = await _adb.ShellCommandAsync(serial, "cat /data/local/tmp/bp_tn.log 2>/dev/null", ct);
                var regMatch = Regex.Match(logOut, @"BP_TEST_NET_REGISTERED:(\d+)");
                if (regMatch.Success)
                {
                    string netId = regMatch.Groups[1].Value;
                    await _adb.ShellCommandAsync(serial, $"settings put global bp_test_net_id {netId}", ct);
                    _log.LogInformation("[{S}] Registered unmetered underlying TEST_NETWORK (netId={NetId}) for NOT_METERED tun0.", serial, netId);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[{S}] Unmetered TEST_NETWORK helper warning.", serial);
        }
    }

    public static string BuildCleanupUnmeteredTestNetCommand() =>
        "rm -f /data/local/tmp/bp_tn.log; " +
        "for p in /proc/[0-9]*/cmdline; do " +
        "pid=${p#/proc/}; pid=${pid%/cmdline}; " +
        "[ \"$pid\" = \"$$\" ] && continue; " +
        "tr '\\0' ' ' < \"$p\" 2>/dev/null | grep -q '^app_process / bp\\.UnmeteredNet' && kill -9 \"$pid\" 2>/dev/null; " +
        "done";

    public static string BuildStartUnmeteredTestNetCommand(string remoteJar) =>
        $"CLASSPATH={remoteJar} setsid app_process / bp.UnmeteredNet </dev/null >/data/local/tmp/bp_tn.log 2>&1";

    private async ValueTask<string> RunInstallWithMiuiDialogAcceptAsync(
        string serial, string installCommand, CancellationToken ct)
    {
        using var dialogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var dialogTask = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 6 && !dialogCts.Token.IsCancellationRequested; i++)
                {
                    await Task.Delay(1500, dialogCts.Token);
                    string xml = await DumpUiXmlWithRetryAsync(serial, "/data/local/tmp/bp_miui_inst.xml", dialogCts.Token);
                    if (string.IsNullOrEmpty(xml)) continue;

                    var btnMatch = Regex.Match(
                        xml,
                        @"(?:resource-id=""android:id/button2""|text=""(?:Install|Cài đặt|Tiếp tục|Accept)"")[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (btnMatch.Success)
                    {
                        int bx = (int.Parse(btnMatch.Groups[1].Value) + int.Parse(btnMatch.Groups[3].Value)) / 2;
                        int by = (int.Parse(btnMatch.Groups[2].Value) + int.Parse(btnMatch.Groups[4].Value)) / 2;
                        await _adb.ShellCommandAsync(serial, $"input tap {bx} {by}", dialogCts.Token);
                    }
                }
            }
            catch { }
        }, dialogCts.Token);

        try
        {
            return await _adb.ShellCommandAsync(serial, installCommand, ct);
        }
        finally
        {
            await dialogCts.CancelAsync();
            try { await dialogTask; } catch { }
            try { await _adb.ShellCommandAsync(serial, "rm -f /data/local/tmp/bp_miui_inst.xml", CancellationToken.None); } catch { }
        }
    }

    private async ValueTask<string> DumpUiXmlWithRetryAsync(string serial, string remotePath, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            string xml = await _adb.ShellCommandAsync(
                serial,
                $"rm -f {remotePath}; (uiautomator dump --compressed {remotePath} >/dev/null 2>&1 || uiautomator dump {remotePath} >/dev/null 2>&1) && cat {remotePath}",
                ct);
            if (xml.Contains("<hierarchy", StringComparison.OrdinalIgnoreCase))
                return xml;

            await Task.Delay(350, ct);
        }

        return string.Empty;
    }
}
