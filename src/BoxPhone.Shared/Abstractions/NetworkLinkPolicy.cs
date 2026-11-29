// ===========================================================================
// BoxPhone.Shared — Network link policy (underlying radio handling)
//
// Android only lets Google Play / GMS download when a NOT_VPN + VALIDATED network
// exists. If WiFi and mobile data are both forced OFF the phone has "no network"
// (Active default network: none) and Play Store stalls even when the tunnel works.
//
// Opt-in config  BoxPhone:KeepUnderlyingNetwork = true  keeps an underlying
// link (WiFi / OTG-LAN) alive. It is only safe together with the root kernel
// redirect (iptables nat OUTPUT REDIRECT + non-DNS UDP REJECT), which captures
// every uid's traffic regardless of which interface it binds to.
// Default = false → previous behaviour (WiFi + 4G forced OFF).
// ===========================================================================
namespace BoxPhone.Shared.Abstractions;

public static class NetworkLinkPolicy
{
    public const string ConfigKey               = "BoxPhone:KeepUnderlyingNetwork";
    public const string RequireZeroTunConfigKey = "BoxPhone:RequireZeroTunStealth";

    /// <summary>Default setting for unrooted VPN APK fallback (strictly disabled by default).</summary>
    public const bool DefaultAllowVpnFallback = false;

    /// <summary>Global runtime policy for allowing unrooted VPN APK fallback (default = false).</summary>
    public static bool AllowVpnFallback { get; set; } = DefaultAllowVpnFallback;

    /// <summary>
    /// Enforces Zero-TUN / Zero-VPN-Flag stealth mode: forbids creating <c>tun0</c> or installing <c>sockstun.apk</c>
    /// on Android devices and requires kernel-level transparent redirection (<c>RootTProxyBootstrapper</c>).
    /// </summary>
    public static bool RequireZeroTunStealth { get; set; } = true;

    /// <summary>
    /// Shell command that removes any third-party VPN/proxy APKs and residual markers from the device.
    /// </summary>
    public const string CleanupLegacyVpnPackagesCommand =
        "for vp in hev.sockstun moe.zhs.sockstun com.github.shadowsocks io.nekohasekai.sagernet com.v2ray.ang com.cloudflare.onedotonedotonedotone; do " +
        "pm uninstall $vp >/dev/null 2>&1 || cmd package uninstall $vp >/dev/null 2>&1 || true; done; " +
        "rm -f /data/local/tmp/.bp_usb_tun_* /data/local/tmp/.bp_sockstun_* /data/local/tmp/.bp_unmetered_net.jar /data/local/tmp/bp_tn.log 2>/dev/null || true; " +
        "settings delete global bp_test_net_id >/dev/null 2>&1 || true";

    /// <summary>
    /// Shell command that wipes all Android global HTTP proxy settings so apps see a clean direct link.
    /// </summary>
    public const string ClearSystemHttpProxyCommand =
        "settings put global http_proxy :0; " +
        "settings delete global http_proxy 2>/dev/null || true; " +
        "settings delete global global_http_proxy_host 2>/dev/null || true; " +
        "settings delete global global_http_proxy_port 2>/dev/null || true; " +
        "settings put global development_settings_enabled 0 2>/dev/null || true; " +
        "settings put secure accessibility_enabled 0 2>/dev/null || true; " +
        "settings delete secure enabled_accessibility_services 2>/dev/null || true; " +
        "settings put secure icon_blacklist vpn 2>/dev/null || true";

    /// <summary>
    /// Shell fragment (no trailing ';') that puts the phone radios into the required state.
    /// </summary>
    public static string RadioCommand(bool keepUnderlyingNetwork) =>
        keepUnderlyingNetwork
            ? "cmd wifi set-wifi-enabled enabled 2>/dev/null; svc wifi enable 2>/dev/null"
            : "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable; svc data disable";

    /// <summary>
    /// True for commerce/social apps (Shopee, TikTok) whose anti-bot SDKs inspect TRANSPORT_VPN
    /// on tun0 and immediately block checkout or live streams.
    /// </summary>
    public static bool IsProtectedTargetApp(string? targetPackageOrApp)
    {
        if (string.IsNullOrWhiteSpace(targetPackageOrApp)) return false;
        return targetPackageOrApp.Contains("shopee", StringComparison.OrdinalIgnoreCase)
            || targetPackageOrApp.Contains("tiktok", StringComparison.OrdinalIgnoreCase)
            || targetPackageOrApp.Contains("com.ss.android.ugc.trill", StringComparison.OrdinalIgnoreCase)
            || targetPackageOrApp.Contains("com.zhiliaoapp.musically", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Never allow VPN APK fallback (sockstun.apk / tun0) for protected Shopee/TikTok devices,
    /// or when <paramref name="requireZeroTunStealth"/> is enabled.
    /// </summary>
    public static bool AllowVpnFallbackForDevice(
        bool    configAllowUnrootedVpnFallback,
        string? targetPackageOrApp,
        bool    requireZeroTunStealth = false)
        => !requireZeroTunStealth && configAllowUnrootedVpnFallback && !IsProtectedTargetApp(targetPackageOrApp);
}

/// <summary>
/// The tunnel rejects every UDP packet except DNS (so QUIC falls back to TCP), which also kills NTP
/// (UDP 123). A phone without SIM/NITZ then slowly drifts and eventually fails TLS certificate
/// checks (Play Store, Shopee). The PC clock is pushed instead — <c>cmd alarm set-time</c> works for
/// the adb shell user without root (verified on Redmi Note 8 / Android 11: -6 s → 0 s).
/// </summary>
public static class DeviceClock
{
    public static string SetTimeCommand(DateTimeOffset nowUtc) =>
        $"cmd alarm set-time {nowUtc.ToUnixTimeMilliseconds()}";
}
