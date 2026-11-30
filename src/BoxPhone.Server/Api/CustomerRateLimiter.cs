using System.Collections.Concurrent;
using System.Net;

namespace BoxPhone.Server.Api;

internal static class CustomerRateLimiter
{
    private static readonly ConcurrentDictionary<string, (int Count, DateTime WindowStart)> _counters = new();
    private const int MaxRequestsPerMinute = 240;
    private const int MaxBuckets = 4096;
    private static long _lastPruneTicks;

    public static bool IsRateLimited(HttpContext ctx)
    {
        string key = ResolveClientIpKey(ctx);
        var now = DateTime.UtcNow;

        if (_counters.Count > 512 &&
            now.Ticks - Interlocked.Read(ref _lastPruneTicks) > TimeSpan.FromMinutes(1).Ticks)
        {
            Interlocked.Exchange(ref _lastPruneTicks, now.Ticks);
            foreach (var kv in _counters)
            {
                if (now - kv.Value.WindowStart > TimeSpan.FromMinutes(2))
                    _counters.TryRemove(kv.Key, out _);
            }
        }

        if (_counters.Count >= MaxBuckets && !_counters.ContainsKey(key))
            key = "overflow-bucket";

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
        if (remote is not null && IPAddress.IsLoopback(remote))
        {
            string shareId = ctx.Request.RouteValues["id"]?.ToString() ?? string.Empty;
            string cfIp = ctx.Request.Headers["CF-Connecting-IP"].ToString().Trim();
            if (IPAddress.TryParse(cfIp, out var parsedCf))
                return $"{parsedCf}:{shareId}";

            string xff = ctx.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrEmpty(xff))
            {
                // Rightmost valid non-empty entry in XFF is appended by the nearest local reverse proxy
                var parts = xff.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = parts.Length - 1; i >= 0; i--)
                {
                    if (IPAddress.TryParse(parts[i], out var parsedXff))
                        return $"{parsedXff}:{shareId}";
                }
            }

            if (!string.IsNullOrEmpty(shareId))
                return $"loopback:{shareId}";
        }
        return remote?.ToString() ?? "unknown";
    }
}
