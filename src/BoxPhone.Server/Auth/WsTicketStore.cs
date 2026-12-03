// ===========================================================================
// BoxPhone.Server.Auth — WsTicketStore
// Single-use short-lived (30s) WebSocket / SignalR authentication tickets
// issued by POST /api/auth/ws-ticket so browser WebSockets never expose the
// long-lived static API key in query strings or server logs.
// ===========================================================================
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;

namespace BoxPhone.Server.Auth;

public sealed record WsTicketGrant(
    string         PrincipalName,
    string         Role,
    string[]       AllowedSerials,
    DateTimeOffset ExpiresUtc);

public static class WsTicketStore
{
    private static readonly ConcurrentDictionary<string, WsTicketGrant> Tickets = new(StringComparer.Ordinal);
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);
    public const int MaxActiveTickets = 4096;

    public static string IssueTicket(TimeSpan? ttl = null, DateTimeOffset? nowUtc = null)
        => IssueTicket(principalName: "ws-ticket-user", role: BoxPhoneRoles.Admin, allowedSerials: [], ttl, nowUtc);

    public static string IssueTicket(ClaimsPrincipal user, TimeSpan? ttl = null, DateTimeOffset? nowUtc = null)
    {
        string role = user.IsInRole(BoxPhoneRoles.Admin)
            ? BoxPhoneRoles.Admin
            : user.IsInRole(BoxPhoneRoles.Operator)
                ? BoxPhoneRoles.Operator
                : throw new InvalidOperationException("Only Admin or Operator callers may request WebSocket control tickets.");

        string name = string.IsNullOrWhiteSpace(user.Identity?.Name) ? $"{role}-ws-user" : user.Identity!.Name!;
        string[] allowedSerials = DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(user)
            ? ["*"]
            : DeviceAccessAuthorizer.GetAllowedSerials(user).ToArray();

        return IssueTicket(name, role, allowedSerials, ttl, nowUtc);
    }

    private static string IssueTicket(
        string principalName,
        string role,
        string[] allowedSerials,
        TimeSpan? ttl,
        DateTimeOffset? nowUtc)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        if (Tickets.Count >= 64)
            PruneExpired(now);

        if (Tickets.Count >= MaxActiveTickets)
        {
            // Evict oldest tickets first to prevent unbounded memory growth under flood
            foreach (var old in Tickets.OrderBy(kv => kv.Value.ExpiresUtc).Take(Tickets.Count - MaxActiveTickets + 1))
                Tickets.TryRemove(old.Key, out _);
        }

        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        string ticket = Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        Tickets[ticket] = new WsTicketGrant(principalName, role, allowedSerials, now + (ttl ?? DefaultTtl));
        return ticket;
    }

    public static bool TryConsumeTicket(string? ticket, DateTimeOffset? nowUtc = null)
        => TryConsumeTicket(ticket, out _, nowUtc);

    public static bool TryConsumeTicket(string? ticket, out WsTicketGrant? grant, DateTimeOffset? nowUtc = null)
    {
        grant = null;
        if (string.IsNullOrWhiteSpace(ticket)) return false;
        if (!Tickets.TryRemove(ticket, out var entry)) return false;
        if (entry.ExpiresUtc < (nowUtc ?? DateTimeOffset.UtcNow)) return false;
        grant = entry;
        return true;
    }

    public static int ActiveCount => Tickets.Count;

    private static void PruneExpired(DateTimeOffset now)
    {
        foreach (var kv in Tickets)
        {
            if (kv.Value.ExpiresUtc < now)
                Tickets.TryRemove(kv.Key, out _);
        }
    }
}
