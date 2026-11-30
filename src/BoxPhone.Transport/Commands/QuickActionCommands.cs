// ===========================================================================
// BoxPhone.Transport.Commands - QuickActionCommands
// Maps UI quick-action names to shell commands. The customer gateway only gets a safe subset.
// ===========================================================================
namespace BoxPhone.Transport.Commands;

public static class QuickActionCommands
{
    /// <summary>Full set available to the authenticated admin studio. Empty string = unsupported.</summary>
    public static string ForAdmin(string? action) => (action ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "settings"      => "am start -a android.settings.SETTINGS",
        "wifi-settings" => "am start -a android.settings.WIFI_SETTINGS",
        "browser"       => AppCommands.OpenBrowser,
        "shopee"        => AppCommands.OpenShopee,
        "tiktok"        => AppCommands.OpenTikTok,
        "playstore"     => AppCommands.OpenPlayStore,
        "clear-apps"    => AppCommands.SafeClearUserApps,
        "reboot"        => "svc power reboot",
        _               => string.Empty
    };

    /// <summary>Restricted subset exposed to public share links. Empty string = unsupported.</summary>
    public static string ForCustomer(string? action) => (action ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "shopee"     => AppCommands.OpenShopee,
        "browser"    => AppCommands.OpenBrowser,
        "playstore"  => AppCommands.OpenPlayStore,
        "clear-apps" => AppCommands.SafeClearUserApps,
        _            => string.Empty
    };
}
