// ===========================================================================
// BoxPhone.Android.Commands - ProxyCommands
// Shell fragments that clean proxy / VPN residue from the phone.
// ===========================================================================
namespace BoxPhone.Android.Commands;

public static class ProxyCommands
{
    /// <summary>Removes any third-party VPN/proxy APKs and residual markers from the device.</summary>
    public const string CleanupLegacyVpnPackages =
        "for vp in hev.sockstun moe.zhs.sockstun com.github.shadowsocks io.nekohasekai.sagernet com.v2ray.ang com.cloudflare.onedotonedotonedotone; do " +
        "pm uninstall $vp >/dev/null 2>&1 || cmd package uninstall $vp >/dev/null 2>&1 || true; done; " +
        "rm -f /data/local/tmp/.bp_usb_tun_* /data/local/tmp/.bp_sockstun_* /data/local/tmp/.bp_unmetered_net.jar /data/local/tmp/bp_tn.log 2>/dev/null || true; " +
        "settings delete global bp_test_net_id >/dev/null 2>&1 || true";

    /// <summary>Wipes all Android global HTTP proxy settings so apps see a clean direct link.</summary>
    public const string ClearSystemHttpProxy =
        "settings delete global global_http_proxy_host 2>/dev/null || true; " +
        "settings delete global global_http_proxy_port 2>/dev/null || true; " +
        "settings put global http_proxy :0; " +
        "settings put global private_dns_mode off 2>/dev/null || true; " +
        "settings put global development_settings_enabled 0 2>/dev/null || true; " +
        "settings put secure accessibility_enabled 0 2>/dev/null || true; " +
        "settings delete secure enabled_accessibility_services 2>/dev/null || true; " +
        "settings put secure icon_blacklist vpn 2>/dev/null || true";
}
