// ===========================================================================
// BoxPhone.Android.Commands - RadioCommands
// Single source of truth for every shell fragment that touches Wi-Fi / mobile data.
// ===========================================================================
namespace BoxPhone.Android.Commands;

public static class RadioCommands
{
    /// <summary>Wi-Fi OFF + mobile data OFF (zero-leak mode).</summary>
    public const string DisableAll =
        "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable; svc data disable";

    /// <summary>Wi-Fi ON (underlying link kept alive; mobile data untouched).</summary>
    public const string EnableWifi =
        "cmd wifi set-wifi-enabled enabled 2>/dev/null; svc wifi enable 2>/dev/null";

    /// <summary>
    /// Gives the phone its radios back: Wi-Fi ON + mobile data ON. Used when BoxPhone stops managing
    /// the device so it is never left offline by an earlier <see cref="DisableAll"/>.
    /// </summary>
    public const string RestoreAll =
        EnableWifi + "; svc data enable 2>/dev/null";

    /// <summary>Shell fragment (no trailing ';') that puts the radios into the state required by the policy.</summary>
    public static string Apply(bool keepUnderlyingNetwork)
        => keepUnderlyingNetwork ? EnableWifi : DisableAll;

    /// <summary>
    /// Detects Android <c>netd</c> DnsResolver servers latched as <c>BROKEN</c> (1800s blackout after
    /// Kill-Switch drops DNS during disconnects/rotations) and bounces Wi-Fi once so a fresh
    /// <c>NetId</c> clears poisoned server state. Zero-op (&lt;30ms) when DNS is healthy.
    /// </summary>
    public const string RecoverDnsIfBroken =
        "su -c 'if dumpsys dnsresolver 2>/dev/null | grep -q BROKEN; then " +
        "cmd wifi set-wifi-enabled disabled 2>/dev/null; svc wifi disable 2>/dev/null; " +
        "sleep 1; " +
        EnableWifi + "; " +
        "for _bpw in 1 2 3 4 5 6 7 8 9 10; do " +
        "sleep 1; ip addr show wlan0 2>/dev/null | grep -q \"inet \" && break; " +
        "done; " +
        "sleep 1; echo BP_WIFI_DNS_RECOVERED; " +
        "fi'";
}
