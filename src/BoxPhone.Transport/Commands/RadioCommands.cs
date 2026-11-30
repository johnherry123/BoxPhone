// ===========================================================================
// BoxPhone.Transport.Commands - RadioCommands
// Single source of truth for every shell fragment that touches Wi-Fi / mobile data.
// ===========================================================================
namespace BoxPhone.Transport.Commands;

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
}
