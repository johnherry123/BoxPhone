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
}
