// ===========================================================================
// BoxPhone.Transport.Commands - AppCommands
// App launch / stop shell fragments shared by the admin UI and the customer gateway.
// ===========================================================================
namespace BoxPhone.Transport.Commands;

public static class AppCommands
{
    private const string Launcher = "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER";

    public const string OpenShopee =
        Launcher + " -n com.shopee.vn/com.shopee.app.biz.home.ui.home.HomeActivity 2>/dev/null || " +
        Launcher + " -p com.shopee.vn";

    public const string OpenPlayStore =
        Launcher + " -n com.android.vending/com.android.vending.AssetBrowserActivity 2>/dev/null || " +
        Launcher + " -p com.android.vending";

    public const string OpenTikTok  = Launcher + " -p com.ss.android.ugc.trill";
    public const string OpenBrowser = "am start -a android.intent.action.VIEW -d 'https://www.google.com'";

    /// <summary>
    /// Force-stops third-party user apps while strictly preserving <c>hev.sockstun</c>,
    /// Google Play Services / Gmail (<c>com.google.*</c>) and Play Store (<c>com.android.*</c>).
    /// Replaces <c>am kill-all</c> which tore down the VPN tunnel and GMS auth services.
    /// </summary>
    public const string SafeClearUserApps =
        "input keyevent 3; for p in $(pm list packages -3 2>/dev/null | cut -d: -f2); do " +
        "case \"$p\" in hew.syncsvc1|hev.sockstun|com.google.*|com.android.*) ;; *) am force-stop \"$p\" 2>/dev/null ;; esac; done";

    public static string BuildForceStop(string? customTargetPackage)
    {
        var packages = new List<string> { "com.shopee.vn", "com.ss.android.ugc.trill" };
        if (!string.IsNullOrWhiteSpace(customTargetPackage))
        {
            string safePkg = new string(customTargetPackage.Trim()
                .Where(c => char.IsLetterOrDigit(c) || c is '.' or '_')
                .ToArray());
            if (!string.IsNullOrWhiteSpace(safePkg) &&
                !packages.Contains(safePkg, StringComparer.OrdinalIgnoreCase))
            {
                packages.Add(safePkg);
            }
        }
        return string.Join("; ", packages.Select(p => $"am force-stop {p}"));
    }
}
