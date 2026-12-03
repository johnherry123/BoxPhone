// ===========================================================================
// BoxPhone.Server.Auth — ApiKey Middleware
//
// Accepts X-Api-Key header OR ?api_key= query param.
// If the key matches Auth:ApiKey in configuration, injects a ClaimsPrincipal
// with an "api" role so downstream [Authorize] endpoints accept the request.
// JWT Bearer is left untouched — both auth paths work in parallel.
// ===========================================================================
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Primitives;

namespace BoxPhone.Server.Auth;

/// <summary>
/// Checks X-Api-Key / ?api_key= before the JWT middleware runs.
/// Runs only when no JWT Bearer token is present, so the two paths are independent.
/// </summary>
public sealed class ApiKeyMiddleware
{
    private sealed record ConfiguredApiPrincipal(string Key, string Name, string Role, string[] AllowedSerials);

    private readonly RequestDelegate                _next;
    private readonly List<ConfiguredApiPrincipal>   _principals;

    public ApiKeyMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next       = next;
        _principals = LoadPrincipals(config);
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        // Skip if already authenticated (JWT Bearer handled it)
        if (ctx.User.Identity?.IsAuthenticated == true)
        {
            await _next(ctx);
            return;
        }

        string? wsTicket = GetWsTicket(ctx);
        if (!string.IsNullOrEmpty(wsTicket) && WsTicketStore.TryConsumeTicket(wsTicket, out var grant) && grant is not null)
        {
            ctx.User = BuildPrincipal("WsTicket", grant.PrincipalName, grant.Role, grant.AllowedSerials);
            await _next(ctx);
            return;
        }

        string? key = GetApiKey(ctx);
        if (!string.IsNullOrEmpty(key))
        {
            foreach (var entry in _principals)
            {
                if (CryptographicEquals(key, entry.Key))
                {
                    ctx.User = BuildPrincipal("ApiKey", entry.Name, entry.Role, entry.AllowedSerials);
                    break;
                }
            }
        }

        await _next(ctx);
    }

    private static ClaimsPrincipal BuildPrincipal(string authType, string name, string role, string[] allowedSerials)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, name),
            new(ClaimTypes.Role, role)
        };
        foreach (string serial in allowedSerials)
        {
            if (!string.IsNullOrWhiteSpace(serial))
                claims.Add(new Claim(BoxPhoneClaimTypes.AllowedSerials, serial.Trim()));
        }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authType));
    }

    private static List<ConfiguredApiPrincipal> LoadPrincipals(IConfiguration config)
    {
        var list = new List<ConfiguredApiPrincipal>();

        string? adminKey = config["Auth:ApiKey"];
        if (!string.IsNullOrWhiteSpace(adminKey))
            list.Add(new ConfiguredApiPrincipal(adminKey, "admin-api-key", BoxPhoneRoles.Admin, ["*"]));

        string? operatorKey = config["Auth:OperatorApiKey"];
        if (!string.IsNullOrWhiteSpace(operatorKey))
        {
            string[] opSerials = ParseSerialList(config["Auth:OperatorAllowedSerials"], config.GetSection("Auth:OperatorAllowedSerials"));
            list.Add(new ConfiguredApiPrincipal(operatorKey, "operator-api-key", BoxPhoneRoles.Operator, opSerials));
        }

        foreach (var section in config.GetSection("Auth:Operators").GetChildren())
        {
            string? k = section["ApiKey"];
            if (string.IsNullOrWhiteSpace(k)) continue;
            string name = string.IsNullOrWhiteSpace(section["Name"]) ? $"operator-{section.Key}" : section["Name"]!.Trim();
            string[] serials = ParseSerialList(section["AllowedSerials"], section.GetSection("AllowedSerials"));
            list.Add(new ConfiguredApiPrincipal(k, name, BoxPhoneRoles.Operator, serials));
        }

        return list;
    }

    private static string[] ParseSerialList(string? csv, IConfigurationSection section)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(csv))
            list.AddRange(csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var child in section.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
                list.Add(child.Value.Trim());
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // -------------------------------------------------------------------------

    private static bool IsRealtimeUpgradePath(PathString path)
        => path.StartsWithSegments("/ws")
        || path.StartsWithSegments("/hub")
        || path.StartsWithSegments("/hubs");

    private static string? GetWsTicket(HttpContext ctx)
    {
        if (!IsRealtimeUpgradePath(ctx.Request.Path))
            return null;

        if (ctx.Request.Query.TryGetValue("ws_ticket", out StringValues ticket) &&
            !StringValues.IsNullOrEmpty(ticket))
            return ticket.ToString();

        if (ctx.Request.Query.TryGetValue("access_token", out StringValues tokenQry) &&
            !StringValues.IsNullOrEmpty(tokenQry))
        {
            string val = tokenQry.ToString();
            // Single-use ticket if NOT matching a JWT (3 segments) or raw API key
            if (!val.Contains('.'))
                return val;
        }
        return null;
    }

    private static string? GetApiKey(HttpContext ctx)
    {
        // 1. Header: X-Api-Key
        if (ctx.Request.Headers.TryGetValue("X-Api-Key", out StringValues hdr) &&
            !StringValues.IsNullOrEmpty(hdr))
            return hdr.ToString();

        // 1b. Header: Authorization: Bearer <api-key> (non-JWT plain API keys)
        string authHdr = ctx.Request.Headers.Authorization.ToString();
        if (authHdr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string bearerVal = authHdr["Bearer ".Length..].Trim();
            if (!string.IsNullOrEmpty(bearerVal) && bearerVal.Count(c => c == '.') != 2)
                return bearerVal;
        }

        // 2. Query string: ?api_key=
        if (ctx.Request.Query.TryGetValue("api_key", out StringValues qry) &&
            !StringValues.IsNullOrEmpty(qry))
            return qry.ToString();

        // 3. Query string: ?access_token= (used by browser WebSocket & SignalR clients)
        if (ctx.Request.Query.TryGetValue("access_token", out StringValues tokenQry) &&
            !StringValues.IsNullOrEmpty(tokenQry))
            return tokenQry.ToString();

        return null;
    }

    /// <summary>
    /// Constant-time string comparison via fixed-size SHA-256 digests so
    /// key length cannot leak through timing side channels.
    /// </summary>
    private static bool CryptographicEquals(string a, string b)
    {
        byte[] ha = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(a));
        byte[] hb = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(ha, hb);
    }
}

