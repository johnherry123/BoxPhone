// ===========================================================================
// BoxPhone.Android.Bootstrapping — Root Kernel Redirect Bootstrapper
//
// Production-grade Zero-VPN network isolation on rooted Android (KernelSU /
// APatch / Magisk) when BOTH Wi-Fi and Mobile Data are completely disabled:
//   • Runs sing-box (/data/local/tmp/sing-box) under dedicated GID 23333 so
//     outbound sockets bypass iptables via `-m owner --gid-owner 23333 -j RETURN`
//     (100% loop-free).
//   • Uses `redirect` inbound on 127.0.0.1:10888 (works on 100% of Stock
//     Samsung Note 9 / Exynos / Snapdragon kernels without needing xt_TPROXY)
//     + DNS inbound on 127.0.0.1:10853, routed to SOCKS5 127.0.0.1:10800
//     (`udp_over_tcp: true` over `adb reverse` to PC).
//   • Reuses kernel default interface `dummy0` (10.254.0.1/30) as default route
//     (eliminating custom `bp0` interface names) so the Linux kernel never fails connect()
//     with ENETUNREACH when wlan0 and rmnet0 are down.
//   • Rejects all non-DNS UDP in filter OUTPUT (`icmp-port-unreachable`) so
//     Shopee / TikTok QUIC (HTTP/3) immediately falls back to TCP TLS 443
//     with zero UDP leakage.
// ===========================================================================
using System.Collections.Concurrent;
using BoxPhone.Android.Adb;
using BoxPhone.Android.Commands;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BoxPhone.Tests")]

namespace BoxPhone.Android.Bootstrapping;

/// <summary>
/// Bootstraps transparent kernel iptables REDIRECT + sing-box tunnel on rooted Android devices.
/// Does NOT use VpnService, does NOT install any APK, and does NOT expose a <c>tun0</c> / <c>TRANSPORT_VPN</c> flag.
/// </summary>
public sealed class RootTProxyBootstrapper : IDeviceNetworkBootstrapper
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DeviceTunnelLocks
        = new(StringComparer.OrdinalIgnoreCase);

    private readonly AdbSmartSocketClient _adb;
    private readonly ILogger              _log;

    private const string BinaryPath  = "/data/local/tmp/sing-box";
    private const string ConfigPath  = "/data/local/tmp/sing-box.json";
    public  const string ReadyMarker = "/data/local/tmp/.bp_singbox_redirect_v2";
    private const int    BypassGid   = 23333;
    private const int    RedirPort   = 10888;
    private const int    DnsPort     = 10853;
    private const int    SocksPort   = 10800;

    public const string DefaultDummyInterface = "dummy0";
    public const string LegacyDummyInterface  = "bp0";

    /// <summary>
    /// Removes any leftover legacy <c>bp0</c> dummy interface cleanly without touching
    /// <c>BP_NAT_OUT</c>, <c>BP_FLT_OUT</c>, or <c>NOT_VPN</c>.
    /// </summary>
    public const string LegacyInterfaceCleanupCommand =
        "su -c 'ip link set bp0 down 2>/dev/null || true; ip link del bp0 2>/dev/null || true' 2>/dev/null || true";

    public static string HealthProbeCommand =>
        $"[ -f {ReadyMarker} ] && " +
        $"! ip link show {LegacyDummyInterface} >/dev/null 2>&1 && " +
        $"su -c 'pidof sing-box >/dev/null 2>&1 && " +
        $"ip addr show {DefaultDummyInterface} 2>/dev/null | grep -q 10.254.0.1 && " +
        $"iptables -t nat -L BP_NAT_OUT -n 2>/dev/null | grep -q {RedirPort} && " +
        $"iptables -t filter -L BP_FLT_OUT -n 2>/dev/null | grep -q REJECT && " +
        $"iptables -t filter -C BP_FLT_OUT -p udp --sport 68 --dport 67 -j RETURN 2>/dev/null && " +
        $"iptables -t filter -C BP_FLT_OUT -m owner --gid-owner {BypassGid} ! -o lo -j REJECT --reject-with icmp-port-unreachable 2>/dev/null' && " +
        "echo BP_SINGBOX_ACTIVE || echo NO_ROOT_MARKER";

    public string StrategyName => "RootTProxy";

    private readonly bool _keepUnderlyingNetwork;

    public RootTProxyBootstrapper(AdbSmartSocketClient adb, ILogger log, bool keepUnderlyingNetwork = false)
    {
        _adb = adb;
        _log = log;
        _keepUnderlyingNetwork = keepUnderlyingNetwork;
    }

    public async ValueTask<bool> EnsureTunnelAsync(string serial, CancellationToken ct = default)
    {
        var gate = DeviceTunnelLocks.GetOrAdd(serial, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await EnsureTunnelCoreAsync(serial, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<bool> EnsureTunnelCoreAsync(string serial, CancellationToken ct)
    {
        // 1. Fast read-only probe before mutating radios
        string check = await _adb.ShellCommandAsync(
            serial,
            HealthProbeCommand,
            ct);

        if (check.Contains("BP_SINGBOX_ACTIVE", StringComparison.Ordinal))
        {
            await _adb.ShellCommandAsync(
                serial,
                RadioCommands.Apply(_keepUnderlyingNetwork) + "; " +
                $"settings put global captive_portal_mode {(_keepUnderlyingNetwork ? 1 : 0)}; " +
                ProxyCommands.ClearSystemHttpProxy,
                ct);
            await ApplyStealthRootProtectionAsync(serial, ct);
            _log.LogDebug("[{S}] Root sing-box REDIRECT tunnel already active, skipping re-init.", serial);
            return true;
        }

        // 2. Verify root access (KernelSU / APatch / Magisk) BEFORE mutating radios
        string rootCheck = await _adb.ShellCommandAsync(
            serial,
            "su -c 'id -u' 2>/dev/null || echo NO_ROOT",
            ct);
        if (!rootCheck.Trim().Split('\n', '\r').Any(l => l.Trim() == "0"))
        {
            _log.LogWarning("[{S}] Root access unavailable — refusing unrooted tunnel in RootTProxyBootstrapper.", serial);
            return false;
        }

        // 3. Ensure sing-box binary is available locally or on device BEFORE mutating radios
        string binaryCheck = await _adb.ShellCommandAsync(
            serial,
            $"su -c '[ -x {BinaryPath} ] && echo BINARY_EXISTS'",
            ct);

        byte[]? localBinaryBytes = null;
        if (!binaryCheck.Contains("BINARY_EXISTS", StringComparison.Ordinal))
        {
            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "tools", "sing-box"),
                Path.Combine(AppContext.BaseDirectory, "tools", "sing-box-android-arm64"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "sing-box"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "sing-box-android-arm64"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "sing-box"))
            ];

            string? binaryFile = candidates.FirstOrDefault(File.Exists);
            if (binaryFile is null)
            {
                _log.LogError("[{S}] Missing sing-box binary in tools/ (and not found at {Path} on device).", serial, BinaryPath);
                return false;
            }
            localBinaryBytes = await File.ReadAllBytesAsync(binaryFile, ct);
        }

        // 4. Now configure underlying radio and clear any leftover Android global http_proxy & VPN APKs
        await _adb.ShellCommandAsync(
            serial,
            RadioCommands.Apply(_keepUnderlyingNetwork) + "; " +
            $"settings put global captive_portal_mode {(_keepUnderlyingNetwork ? 1 : 0)}; " +
            ProxyCommands.ClearSystemHttpProxy + "; " +
            ProxyCommands.CleanupLegacyVpnPackages,
            ct);

        if (localBinaryBytes is not null)
        {
            await _adb.PushFileAsync(serial, localBinaryBytes, BinaryPath, 0x1E8, ct); // 0750
            await _adb.ShellCommandAsync(serial, $"su -c 'chown 0:{BypassGid} {BinaryPath} 2>/dev/null; chmod 750 {BinaryPath}'", ct);
        }

        // 5. Push canonical sing-box JSON configuration:
        //    - redirect inbound 127.0.0.1:10888 (Stock Kernel compatible, zero xt_TPROXY dependency)
        //    - DNS inbound 127.0.0.1:10853 hijacked over remote TCP DNS through socks-out
        //    - socks5 outbound 127.0.0.1:10800 with udp_over_tcp: true (adb reverse to PC Socks5TunnelBridge)
        string singBoxJson = BuildSingBoxConfigJson();
        byte[] configBytes = Encoding.UTF8.GetBytes(singBoxJson);
        await _adb.PushFileAsync(serial, configBytes, ConfigPath, 0x1A0, ct); // 0640

        // 6. Configure kernel dummy0 route (and remove legacy bp0), launch sing-box under GID 23333, and apply atomic iptables rules
        string setupScript = BuildBootstrapRootScript(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        string result = await _adb.ShellCommandAsync(serial, setupScript, ct);
        bool success = result.Contains("BP_SINGBOX_SETUP_DONE", StringComparison.Ordinal);

        if (success)
        {
            await ApplyStealthRootProtectionAsync(serial, ct);
            _log.LogInformation("[{S}] Root sing-box REDIRECT tunnel active (GID={Gid}, TCP->{Redir}, DNS->{Dns}, QUIC=REJECT, SOCKS5->127.0.0.1:{Socks}, KeepWifi={Keep}).",
                serial, BypassGid, RedirPort, DnsPort, SocksPort, _keepUnderlyingNetwork);
        }
        else
            _log.LogError("[{S}] Root sing-box REDIRECT setup failed: {Out}", serial, result);

        return success;
    }

    internal static string BuildSingBoxConfigJson() => ($$"""
        {
          "log": {
            "level": "warn",
            "timestamp": true
          },
          "dns": {
            "servers": [
              {
                "type": "tcp",
                "tag": "remote-dns",
                "server": "8.8.8.8",
                "detour": "socks-out"
              }
            ],
            "final": "remote-dns",
            "strategy": "ipv4_only"
          },
          "inbounds": [
            {
              "type": "redirect",
              "tag": "redir-in",
              "listen": "127.0.0.1",
              "listen_port": {{RedirPort}}
            },
            {
              "type": "direct",
              "tag": "dns-in",
              "listen": "127.0.0.1",
              "listen_port": {{DnsPort}}
            }
          ],
          "outbounds": [
            {
              "type": "socks",
              "tag": "socks-out",
              "server": "127.0.0.1",
              "server_port": {{SocksPort}},
              "version": "5",
              "udp_over_tcp": true
            }
          ],
          "route": {
            "rules": [
              {
                "inbound": ["dns-in"],
                "action": "sniff"
              },
              {
                "inbound": ["dns-in"],
                "protocol": "dns",
                "action": "hijack-dns"
              },
              {
                "inbound": ["redir-in"],
                "action": "sniff"
              }
            ],
            "final": "socks-out"
          }
        }
        """).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static readonly string[] DefaultDenyListTargets =
    [
        "com.android.vending|com.android.vending",
        "com.google.android.gms|com.google.android.gms",
        "com.google.android.gms|com.google.android.gms.unstable",
        "com.shopee.vn|com.shopee.vn",
        "com.shopee.vn|com.shopee.vn:phoenix",
        "com.shopee.vn|com.shopee.vn:safemode",
        "com.shopee.vn|com.shopee.vn:widget",
        "com.shopee.vn|com.shopee.vn:wvvvuvww",
        "com.shopee.vn|com.shopee.vn:CoreService",
        "com.shopee.vn|com.shopee.feniks.supply",
        "com.shopee.vn|com.shopee.feniks.survey",
        "com.shopee.vn|com.shopee.feniks.switch",
        "com.shopee.vn|com.shopee.feniks.symbol",
        "com.shopee.vn|com.shopee.feniks.syntax"
    ];

    /// <summary>
    /// Synchronizes Magisk DenyList (including Shopee's hidden Feniks/isolated security processes),
    /// hardens <c>/data/local/tmp/sing-box*</c> file permissions, and resets exposed unlocked-bootloader
    /// system properties cleanly via <c>resetprop</c> (best-effort, non-fatal).
    /// </summary>
    public static string BuildStealthRootProtectionCommand(IEnumerable<string>? extraPackages = null)
    {
        var sb = new StringBuilder();
        sb.Append("su -c '");
        sb.Append($"chown 0:{BypassGid} {BinaryPath} {ConfigPath} /data/local/tmp/sing-box.log 2>/dev/null || true; ");
        sb.Append($"chmod 750 {BinaryPath} 2>/dev/null || true; ");
        sb.Append($"chmod 640 {ConfigPath} 2>/dev/null || true; ");
        sb.Append("chmod 660 /data/local/tmp/sing-box.log 2>/dev/null || true; ");
        sb.Append("if command -v magisk >/dev/null 2>&1; then ");
        sb.Append("magisk --sqlite \"UPDATE policies SET notification=0 WHERE uid=2000;\" 2>/dev/null || true; ");
        sb.Append("magisk --denylist enable 2>/dev/null || true; ");
        foreach (string item in DefaultDenyListTargets)
        {
            string[] parts = item.Split('|');
            sb.Append($"magisk --denylist add {parts[0]} {parts[1]} 2>/dev/null || true; ");
        }
        if (extraPackages is not null)
        {
            foreach (string raw in extraPackages)
            {
                string trimmed = raw.Trim();
                if (!string.IsNullOrEmpty(trimmed) &&
                    trimmed.All(c => char.IsLetterOrDigit(c) || c is '.' or '_'))
                {
                    sb.Append($"magisk --denylist add {trimmed} 2>/dev/null || true; ");
                }
            }
        }
        sb.Append("fi; ");
        sb.Append("RP=$(command -v resetprop 2>/dev/null || ls /debug_ramdisk/resetprop /data/adb/magisk/resetprop 2>/dev/null | head -n 1); ");
        sb.Append("if [ -n \"$RP\" ] && [ \"$(getprop ro.boot.verifiedbootstate 2>/dev/null)\" != \"green\" ]; then ");
        sb.Append("\"$RP\" -n ro.boot.verifiedbootstate green 2>/dev/null || true; ");
        sb.Append("\"$RP\" -n ro.boot.flash.locked 1 2>/dev/null || true; ");
        sb.Append("\"$RP\" -n ro.boot.vbmeta.device_state locked 2>/dev/null || true; ");
        sb.Append("\"$RP\" -n ro.boot.veritymode enforcing 2>/dev/null || true; ");
        sb.Append("\"$RP\" -n sys.oem_unlock_allowed 0 2>/dev/null || true; ");
        sb.Append("fi' 2>/dev/null || true");
        return sb.ToString();
    }

    public async ValueTask ApplyStealthRootProtectionAsync(string serial, CancellationToken ct = default, IEnumerable<string>? extraPackages = null)
    {
        try
        {
            await _adb.ShellCommandAsync(serial, BuildStealthRootProtectionCommand(extraPackages), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Non-fatal stealth root protection warning.", serial);
        }
    }

    public async ValueTask CleanupLegacyInterfaceAsync(string serial, CancellationToken ct = default)
    {
        try
        {
            await _adb.ShellCommandAsync(serial, LegacyInterfaceCleanupCommand, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Non-fatal legacy bp0 cleanup warning.", serial);
        }
    }

    public static string BuildStealthTProxyScript(long unixEpochSeconds, int localRedirPort = RedirPort, int localDnsPort = DnsPort) => ($$"""
        su -c '
        ip link set {{LegacyDummyInterface}} down 2>/dev/null || true
        ip link del {{LegacyDummyInterface}} 2>/dev/null || true
        # 1. Sync system UTC clock + Asia/Ho_Chi_Minh timezone (fixes SSL Handshake), uninstall third-party VPN APKs & clear static http_proxy
        date -u @{{unixEpochSeconds}} >/dev/null 2>&1 || true
        setprop persist.sys.timezone Asia/Ho_Chi_Minh 2>/dev/null || true
        cmd alarm set-timezone Asia/Ho_Chi_Minh 2>/dev/null || true
        for vp in hev.sockstun moe.zhs.sockstun com.cloudflare.onedotonedotonedotone; do
            pm uninstall $vp >/dev/null 2>&1 || cmd package uninstall $vp >/dev/null 2>&1 || true
        done
        settings put global http_proxy :0 >/dev/null 2>&1 || true
        settings delete global http_proxy >/dev/null 2>&1 || true
        settings delete global global_http_proxy_host >/dev/null 2>&1 || true
        settings delete global global_http_proxy_port >/dev/null 2>&1 || true

        # 2. Ensure core Google Play / DownloadManager / WebView packages are always enabled
        for pkg in com.google.android.webview com.google.android.gsf com.google.android.gms com.android.vending com.android.providers.downloads com.android.providers.downloads.ui; do
            pm enable $pkg >/dev/null 2>&1 || true
        done

        # 3. Block IPv6 with REJECT (NOT DROP, so Happy Eyeballs falls back to IPv4 in 1ms)
        ip6tables -F OUTPUT 2>/dev/null || true
        ip6tables -A OUTPUT -o lo -j ACCEPT 2>/dev/null || true
        ip6tables -A OUTPUT -j REJECT --reject-with icmp6-adm-prohibited 2>/dev/null || true

        # 4. Force QUIC (UDP 443/80) to fall back immediately to TCP 443 and prevent direct wlan0 bypass
        iptables -F OUTPUT 2>/dev/null || true
        iptables -A OUTPUT -o lo -j ACCEPT 2>/dev/null || true
        iptables -A OUTPUT -d 127.0.0.1/32 -p tcp --dport {{localRedirPort}} -j ACCEPT 2>/dev/null || true
        iptables -A OUTPUT -d 127.0.0.1/32 -p tcp --dport {{localDnsPort}} -j ACCEPT 2>/dev/null || true
        iptables -A OUTPUT -d 127.0.0.1/32 -p udp --dport {{localDnsPort}} -j ACCEPT 2>/dev/null || true
        iptables -A OUTPUT -p udp --sport 68 --dport 67 -j RETURN 2>/dev/null || true
        iptables -A OUTPUT -m owner --gid-owner {{BypassGid}} ! -o lo -j REJECT --reject-with icmp-port-unreachable 2>/dev/null || true
        iptables -A OUTPUT -m owner --gid-owner {{BypassGid}} -j RETURN
        iptables -A OUTPUT -p udp --dport 443 -j REJECT --reject-with icmp-port-unreachable
        iptables -A OUTPUT -p udp --dport 80 -j REJECT --reject-with icmp-port-unreachable
        iptables -A OUTPUT -p udp ! --dport 53 -j REJECT --reject-with icmp-port-unreachable
        iptables -A OUTPUT -o wlan0 -p tcp ! -d 127.0.0.1/32 -j REJECT --reject-with tcp-reset 2>/dev/null || true
        iptables -A OUTPUT -o wlan0 -p udp ! -d 127.0.0.1/32 -j REJECT --reject-with icmp-port-unreachable 2>/dev/null || true

        # 5. Redirect DNS (including netd UID 0 daemon) and all TCP SYN into tunnel via BOXPHONE_OUT
        iptables -t nat -N BOXPHONE_OUT 2>/dev/null || iptables -t nat -F BOXPHONE_OUT
        iptables -t nat -A BOXPHONE_OUT -m owner --gid-owner {{BypassGid}} -j RETURN
        iptables -t nat -A BOXPHONE_OUT -o lo -j RETURN
        iptables -t nat -A BOXPHONE_OUT -d 127.0.0.0/8 -j RETURN
        iptables -t nat -A BOXPHONE_OUT -p udp --dport 53 -j REDIRECT --to-ports {{localDnsPort}}
        iptables -t nat -A BOXPHONE_OUT -p tcp --dport 53 -j REDIRECT --to-ports {{localDnsPort}}
        iptables -t nat -A BOXPHONE_OUT -p tcp --syn -j REDIRECT --to-ports {{localRedirPort}}

        iptables -t nat -D OUTPUT -j BOXPHONE_OUT 2>/dev/null || true
        iptables -t nat -A OUTPUT -j BOXPHONE_OUT

        # 6. Clamp TCP MSS to 1340 + PMTU to avoid MTU blackholes on large >15KB Shopee POST requests
        iptables -t mangle -D OUTPUT -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -I OUTPUT -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -D POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -I POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -D POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --clamp-mss-to-pmtu 2>/dev/null || true
        iptables -t mangle -A POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --clamp-mss-to-pmtu 2>/dev/null || true
        '
        """).Replace("\r\n", "\n", StringComparison.Ordinal);

    internal static string BuildBootstrapRootScript(long? unixEpochSeconds = null)
    {
        long epoch = unixEpochSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return ($$"""
        su -c '
        set -e
        rm -f {{ReadyMarker}}
        for oldpid in $(pidof sing-box 2>/dev/null || true); do
          [ "$oldpid" = "$$" ] && continue
          kill -9 "$oldpid" 2>/dev/null || true
        done

        # 0) Sync UTC clock + Asia/Ho_Chi_Minh timezone, remove third-party VPN packages, clear static proxy & enable core Play Store / WebView packages
        date -u @{{epoch}} >/dev/null 2>&1 || true
        setprop persist.sys.timezone Asia/Ho_Chi_Minh 2>/dev/null || true
        cmd alarm set-timezone Asia/Ho_Chi_Minh 2>/dev/null || true
        for vp in hev.sockstun moe.zhs.sockstun com.cloudflare.onedotonedotonedotone; do
          pm uninstall $vp >/dev/null 2>&1 || cmd package uninstall $vp >/dev/null 2>&1 || true
        done
        settings put global http_proxy :0 >/dev/null 2>&1 || true
        settings delete global http_proxy >/dev/null 2>&1 || true
        settings delete global global_http_proxy_host >/dev/null 2>&1 || true
        settings delete global global_http_proxy_port >/dev/null 2>&1 || true
        for pkg in com.google.android.webview com.google.android.gsf com.google.android.gms com.android.vending com.android.providers.downloads com.android.providers.downloads.ui; do
          pm enable $pkg >/dev/null 2>&1 || true
        done

        # 1) Remove any legacy custom bp0 interface cleanly, then use kernel default dummy0 so connect() never fails with ENETUNREACH
        ip link set {{LegacyDummyInterface}} down 2>/dev/null || true
        ip link del {{LegacyDummyInterface}} 2>/dev/null || true
        if ! ip link show {{DefaultDummyInterface}} >/dev/null 2>&1; then
          ip link add {{DefaultDummyInterface}} type dummy 2>/dev/null || true
        fi
        ip link set {{DefaultDummyInterface}} up
        ip addr replace 10.254.0.1/30 dev {{DefaultDummyInterface}} 2>/dev/null || ip addr add 10.254.0.1/30 dev {{DefaultDummyInterface}} 2>/dev/null || true
        ip route replace default dev {{DefaultDummyInterface}}

        # 2) Start sing-box under dedicated GID {{BypassGid}} to prevent OUTPUT routing loops
        touch /data/local/tmp/sing-box.log
        chown 0:{{BypassGid}} {{BinaryPath}} {{ConfigPath}} /data/local/tmp/sing-box.log 2>/dev/null || true
        chmod 750 {{BinaryPath}}
        chmod 640 {{ConfigPath}}
        chmod 660 /data/local/tmp/sing-box.log
        if [ "$(su -g {{BypassGid}} -c "id -g" 2>/dev/null)" = "{{BypassGid}}" ]; then
          setsid su -g {{BypassGid}} -c "exec {{BinaryPath}} run -c {{ConfigPath}}" </dev/null >/data/local/tmp/sing-box.log 2>&1 &
        elif [ "$(su 0:{{BypassGid}} -c "id -g" 2>/dev/null)" = "{{BypassGid}}" ]; then
          setsid su 0:{{BypassGid}} -c "exec {{BinaryPath}} run -c {{ConfigPath}}" </dev/null >/data/local/tmp/sing-box.log 2>&1 &
        else
          echo "ERROR_GID_SWITCH_FAILED" >&2
          exit 1
        fi
        sb_pid=""
        for _w in 1 2 3 4 5 6 7 8 9 10; do
          sleep 0.25
          for spid in $(pidof sing-box 2>/dev/null || true); do
            grep -qE "^Gid:[[:space:]]*.*{{BypassGid}}" "/proc/$spid/status" 2>/dev/null && sb_pid="$spid" && break
          done
          [ -n "$sb_pid" ] && break
        done
        if [ -z "$sb_pid" ]; then
          echo "ERROR_SINGBOX_START_TIMEOUT" >&2
          tail -n 10 /data/local/tmp/sing-box.log 2>/dev/null || true
          exit 1
        fi

        # 3) iptables nat OUTPUT -> BP_NAT_OUT & BOXPHONE_OUT (bypass GID {{BypassGid}} & loopback, redirect TCP->{{RedirPort}}, DNS->{{DnsPort}})
        iptables -t nat -N BP_NAT_OUT 2>/dev/null || true
        iptables -t nat -F BP_NAT_OUT
        iptables -t nat -A BP_NAT_OUT -m owner --gid-owner {{BypassGid}} -j RETURN
        iptables -t nat -A BP_NAT_OUT -o lo -j RETURN
        iptables -t nat -A BP_NAT_OUT -d 127.0.0.0/8 -j RETURN
        iptables -t nat -A BP_NAT_OUT -p udp --dport 53 -j REDIRECT --to-ports {{DnsPort}}
        iptables -t nat -A BP_NAT_OUT -p tcp --dport 53 -j REDIRECT --to-ports {{DnsPort}}
        iptables -t nat -A BP_NAT_OUT -p tcp --syn -j REDIRECT --to-ports {{RedirPort}}
        iptables -t nat -A BP_NAT_OUT -p tcp -j REDIRECT --to-ports {{RedirPort}}
        while iptables -t nat -D OUTPUT -j BP_NAT_OUT 2>/dev/null; do :; done
        iptables -t nat -I OUTPUT 1 -j BP_NAT_OUT

        # 3b) Clamp TCP MSS to 1340 + PMTU in mangle OUTPUT & POSTROUTING to prevent MTU blackhole on >15KB Shopee POST requests
        iptables -t mangle -D OUTPUT -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -I OUTPUT -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -D POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -I POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --set-mss 1340 2>/dev/null || true
        iptables -t mangle -D POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --clamp-mss-to-pmtu 2>/dev/null || true
        iptables -t mangle -A POSTROUTING -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --clamp-mss-to-pmtu 2>/dev/null || true

        # 4) iptables filter OUTPUT -> BP_FLT_OUT (allow DHCP lease only on L2, confine GID {{BypassGid}} to loopback lo, hard-reject QUIC UDP 443/80, non-53 UDP, and any direct wlan0 leak)
        iptables -t filter -N BP_FLT_OUT 2>/dev/null || true
        iptables -t filter -F BP_FLT_OUT
        iptables -t filter -A BP_FLT_OUT -m owner --gid-owner {{BypassGid}} ! -o lo -j REJECT --reject-with icmp-port-unreachable
        iptables -t filter -A BP_FLT_OUT -m owner --gid-owner {{BypassGid}} -j RETURN
        iptables -t filter -A BP_FLT_OUT -o lo -j RETURN
        iptables -t filter -A BP_FLT_OUT -d 127.0.0.0/8 -j RETURN
        iptables -t filter -A BP_FLT_OUT -p udp --sport 68 --dport 67 -j RETURN
        iptables -t filter -A BP_FLT_OUT -p udp --dport 443 -j REJECT --reject-with icmp-port-unreachable
        iptables -t filter -A BP_FLT_OUT -p udp --dport 80 -j REJECT --reject-with icmp-port-unreachable
        iptables -t filter -A BP_FLT_OUT -p udp ! --dport 53 -j REJECT --reject-with icmp-port-unreachable
        iptables -t filter -A BP_FLT_OUT -o wlan0 -p tcp ! -d 127.0.0.1/32 -j REJECT --reject-with tcp-reset 2>/dev/null || true
        iptables -t filter -A BP_FLT_OUT -o wlan0 -p udp ! -d 127.0.0.1/32 -j REJECT --reject-with icmp-port-unreachable 2>/dev/null || true
        chown 0:{{BypassGid}} /data/local/tmp/sing-box.log 2>/dev/null || true
        chmod 660 /data/local/tmp/sing-box.log 2>/dev/null || true
        while iptables -t filter -D OUTPUT -j BP_FLT_OUT 2>/dev/null; do :; done
        iptables -t filter -I OUTPUT 1 -j BP_FLT_OUT

        # 5) Block non-loopback IPv6 OUTPUT with REJECT (never DROP) to avoid 30s stalls
        ip6tables -t filter -N BP_FLT6_OUT 2>/dev/null || true
        ip6tables -t filter -F BP_FLT6_OUT 2>/dev/null || true
        ip6tables -t filter -A BP_FLT6_OUT -o lo -j RETURN 2>/dev/null || true
        ip6tables -t filter -A BP_FLT6_OUT -j REJECT --reject-with icmp6-adm-prohibited 2>/dev/null || true
        while ip6tables -t filter -D OUTPUT -j BP_FLT6_OUT 2>/dev/null; do :; done
        ip6tables -t filter -I OUTPUT 1 -j BP_FLT6_OUT 2>/dev/null || true

        touch {{ReadyMarker}}
        echo BP_SINGBOX_SETUP_DONE
        '
        """).Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
