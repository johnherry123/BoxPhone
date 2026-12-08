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
// Shell fragments live in BoxPhone.Android.Commands.RadioCommands (this type is pure policy).
// ===========================================================================
namespace BoxPhone.Shared.Abstractions;

public static class NetworkLinkPolicy
{
    public const string ConfigKey                   = "BoxPhone:KeepUnderlyingNetwork";
    public const string RequireZeroTunConfigKey     = "BoxPhone:RequireZeroTunStealth";
    public const string RequiredProxyCountryConfigKey = "BoxPhone:RequiredProxyCountry";
    public const string RejectFlaggedProxyConfigKey = "BoxPhone:RejectFlaggedProxyIp";
    public const string DefaultRequiredProxyCountry = "VN";

    /// <summary>
    /// Normalizes <c>BoxPhone:RequiredProxyCountry</c>: <see langword="null"/> defaults to <c>"VN"</c>;
    /// explicit empty string, <c>"*"</c>, or <c>"ANY"</c> disables country pinning.
    /// </summary>
    public static string? ResolveRequiredProxyCountry(string? configured)
    {
        if (configured is null)
            return DefaultRequiredProxyCountry;

        string trimmed = configured.Trim();
        if (trimmed.Length == 0 ||
            string.Equals(trimmed, "*", StringComparison.Ordinal) ||
            string.Equals(trimmed, "ANY", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed.ToUpperInvariant();
    }

    /// <summary>Returns the canonical Android locale tag associated with a proxy exit country, when known.</summary>
    public static string? ResolveLocaleForCountry(string? countryCode)
        => string.Equals(countryCode?.Trim(), "VN", StringComparison.OrdinalIgnoreCase)
            ? "vi-VN"
            : null;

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
    /// unassigned devices (<c>targetPackageOrApp</c> null/empty), or when <paramref name="requireZeroTunStealth"/> is enabled.
    /// </summary>
    public static bool AllowVpnFallbackForDevice(
        bool    configAllowUnrootedVpnFallback,
        string? targetPackageOrApp,
        bool    requireZeroTunStealth = false)
        => !requireZeroTunStealth
        && configAllowUnrootedVpnFallback
        && !string.IsNullOrWhiteSpace(targetPackageOrApp)
        && !IsProtectedTargetApp(targetPackageOrApp);
}
