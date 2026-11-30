namespace BoxPhone.Application.Orders;

public static class VietnamTimeHelper
{
    private static readonly TimeZoneInfo VietnamTz = ResolveVietnamTimeZone();

    private static TimeZoneInfo ResolveVietnamTimeZone()
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Ho_Chi_Minh", out var iana))
            return iana;
        if (TimeZoneInfo.TryFindSystemTimeZoneById("SE Asia Standard Time", out var win))
            return win;
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "Indochina Time", "Indochina Time");
    }

    public static DateTimeOffset NowInVietnam()
        => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, VietnamTz);

    public static string ToDateKey(DateTimeOffset timestamp)
        => TimeZoneInfo.ConvertTime(timestamp, VietnamTz).ToString("yyyy-MM-dd");

    public static string GetTodayDateKey()
        => NowInVietnam().ToString("yyyy-MM-dd");

    public static string FormatVietnamDateTime(DateTimeOffset timestamp)
        => TimeZoneInfo.ConvertTime(timestamp, VietnamTz).ToString("yyyy-MM-dd HH:mm:ss");
}
