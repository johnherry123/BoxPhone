using System.Collections.Concurrent;

namespace BoxPhone.Server.Api;

internal static class CustomerRateLimiter
{
    private static readonly ConcurrentDictionary<string, (int Count, DateTime WindowStart)> _counters = new();
    private const int MaxRequestsPerMinute = 240;
    private static long _lastPruneTicks;

    public static bool IsRateLimited(HttpContext ctx)
    {
        string key = ResolveClientIpKey(ctx);
        var now = DateTime.UtcNow;

        if (_counters.Count > 1024 &&
            now.Ticks - Interlocked.Read(ref _lastPruneTicks) > TimeSpan.FromMinutes(2).Ticks)
        {
            Interlocked.Exchange(ref _lastPruneTicks, now.Ticks);
            foreach (var kv in _counters)
            {
                if (now - kv.Value.WindowStart > TimeSpan.FromMinutes(2))
                    _counters.TryRemove(kv.Key, out _);
            }
        }

        var entry = _counters.AddOrUpdate(key,
            _ => (1, now),
            (_, prev) => now - prev.WindowStart > TimeSpan.FromMinutes(1)
                ? (1, now)
                : (prev.Count + 1, prev.WindowStart));
        return entry.Count > MaxRequestsPerMinute;
    }

    private static string ResolveClientIpKey(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is not null && System.Net.IPAddress.IsLoopback(remote))
        {
            string cfIp = ctx.Request.Headers["CF-Connecting-IP"].ToString().Trim();
            if (!string.IsNullOrEmpty(cfIp)) return cfIp;

            string xff = ctx.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrEmpty(xff))
            {
                string first = xff.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(first)) return first;
            }
        }
        return remote?.ToString() ?? "unknown";
    }
}
