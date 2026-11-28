// ===========================================================================
// BoxPhone.Server.Auth — WsTicketStore
// Single-use short-lived (30s) WebSocket / SignalR authentication tickets
// issued by POST /api/auth/ws-ticket so browser WebSockets never expose the
// long-lived static API key in query strings or server logs.
// ===========================================================================
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace BoxPhone.Server.Auth;

public static class WsTicketStore
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Tickets = new(StringComparer.Ordinal);
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

    public static string IssueTicket(TimeSpan? ttl = null, DateTimeOffset? nowUtc = null)
    {
        PruneExpired(nowUtc ?? DateTimeOffset.UtcNow);
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        string ticket = Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        Tickets[ticket] = (nowUtc ?? DateTimeOffset.UtcNow) + (ttl ?? DefaultTtl);
        return ticket;
    }

    public static bool TryConsumeTicket(string? ticket, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(ticket)) return false;
        if (!Tickets.TryRemove(ticket, out var expiresUtc)) return false;
        return expiresUtc >= (nowUtc ?? DateTimeOffset.UtcNow);
    }

    public static int ActiveCount => Tickets.Count;

    private static void PruneExpired(DateTimeOffset now)
    {
        foreach (var kv in Tickets)
        {
            if (kv.Value < now)
                Tickets.TryRemove(kv.Key, out _);
        }
    }
}
