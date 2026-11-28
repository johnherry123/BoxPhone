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
    public const string ConfigKey = "BoxPhone:KeepUnderlyingNetwork";

    /// <summary>
    /// Shell fragment (no trailing ';') that puts the phone radios into the required state.
    /// </summary>
    public static string RadioCommand(bool keepUnderlyingNetwork) =>
        keepUnderlyingNetwork
            ? "svc wifi enable 2>/dev/null"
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
    /// regardless of global config.
    /// </summary>
    public static bool AllowVpnFallbackForDevice(bool configAllowUnrootedVpnFallback, string? targetPackageOrApp)
        => configAllowUnrootedVpnFallback && !IsProtectedTargetApp(targetPackageOrApp);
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
