// ===========================================================================
// BoxPhone.Runtime.Workflow — WorkflowTime (GMT+7 helpers for flash-sale timing)
// ===========================================================================
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BoxPhone.Runtime.Workflow;

public static class WorkflowTime
{
    public static readonly TimeSpan Gmt7 = TimeSpan.FromHours(7);

    /// <summary>
    /// Parses an absolute time ("2026-12-12T00:00:00" = GMT+7 unless it ends with Z / ±hh:mm)
    /// or a time-of-day ("12:00:00" = today in GMT+7).
    /// </summary>
    public static bool TryParseGmt7(string? text, DateTimeOffset now, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        var inv = CultureInfo.InvariantCulture;

        // time of day
        if (TimeSpan.TryParseExact(text, [@"hh\:mm\:ss", @"hh\:mm", @"hh\:mm\:ss\.fff"], inv, out var tod) &&
            tod >= TimeSpan.Zero && tod < TimeSpan.FromDays(1))
        {
            var local = now.ToOffset(Gmt7);
            result = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, Gmt7) + tod;
            return true;
        }

        // explicit offset
        if (Regex.IsMatch(text, @"(Z|[+-]\d{2}:\d{2})$"))
            return DateTimeOffset.TryParse(text, inv, DateTimeStyles.None, out result);

        // naive local time → GMT+7
        if (DateTime.TryParse(text, inv, DateTimeStyles.None, out var dt))
        {
            result = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), Gmt7);
            return true;
        }
        return false;
    }
}
