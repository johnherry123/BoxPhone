// ===========================================================================
// BoxPhone.Android.Commands - ClockCommands
// The tunnel rejects every UDP packet except DNS (which also kills NTP, UDP 123). A phone without
// SIM/NITZ then drifts and eventually fails TLS checks. The PC clock is pushed instead:
// `cmd alarm set-time` works for the adb shell user without root.
// ===========================================================================
namespace BoxPhone.Android.Commands;

public static class ClockCommands
{
    public static string SetTime(DateTimeOffset nowUtc)
        => $"cmd alarm set-time {nowUtc.ToUnixTimeMilliseconds()}";

    public static string SanitizeTimezone(string? timezone)
    {
        string s = new((timezone ?? string.Empty).Where(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '+').ToArray());
        return string.IsNullOrWhiteSpace(s) ? "Asia/Ho_Chi_Minh" : s;
    }

    public static string SanitizeLocale(string? locale)
    {
        string s = new string((locale ?? "vi-VN").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray()).Replace('_', '-');
        return string.IsNullOrWhiteSpace(s) ? "vi-VN" : s;
    }

    /// <summary>
    /// Builds a single ADB shell command that synchronizes Android timezone and, when provided,
    /// aligns both <c>settings system system_locales</c> and <c>persist.sys.locale</c>.
    /// </summary>
    public static string SetTimezoneAndLocale(string? timezone, string? locale = null)
    {
        string safeTz = SanitizeTimezone(timezone);
        string cmd = $"cmd alarm set-timezone {safeTz}; setprop persist.sys.timezone {safeTz}";

        if (!string.IsNullOrWhiteSpace(locale))
        {
            string safeLocale = SanitizeLocale(locale);
            cmd += $"; settings put system system_locales {safeLocale} 2>/dev/null || true; su -c \"setprop persist.sys.locale {safeLocale}\" 2>/dev/null || true";
        }

        return cmd;
    }
}
