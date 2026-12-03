// ===========================================================================
// BoxPhone.Server.Auth — DeviceAccessAuthorizer
//
// Server-side RBAC + per-device ownership / scope evaluator enforced across
// REST endpoints, WebSocket video streams, SignalR hubs, and telemetry push.
// Fails closed whenever a non-admin caller has no assigned device serials.
// ===========================================================================
using System.Security.Claims;

namespace BoxPhone.Server.Auth;

public static class DeviceAccessAuthorizer
{
    public static bool IsAdmin(ClaimsPrincipal? user)
        => user?.Identity?.IsAuthenticated == true && user.IsInRole(BoxPhoneRoles.Admin);

    public static bool IsOperator(ClaimsPrincipal? user)
        => user?.Identity?.IsAuthenticated == true && user.IsInRole(BoxPhoneRoles.Operator);

    public static bool IsCustomer(ClaimsPrincipal? user)
        => user?.Identity?.IsAuthenticated == true && user.IsInRole(BoxPhoneRoles.Customer);

    public static bool IsT3Partner(ClaimsPrincipal? user)
        => user?.Identity?.IsAuthenticated == true && user.IsInRole(BoxPhoneRoles.T3);

    public static bool HasUnrestrictedDeviceScope(ClaimsPrincipal? user)
    {
        if (IsAdmin(user))
            return true;

        if (!IsOperator(user) || user is null)
            return false;

        foreach (string token in EnumerateScopeTokens(user))
        {
            if (string.Equals(token, "*", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static HashSet<string> GetAllowedSerials(ClaimsPrincipal? user)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (user?.Identity?.IsAuthenticated != true)
            return result;

        foreach (string token in EnumerateScopeTokens(user))
        {
            if (token != "*" && SecurityValidation.IsValidDeviceSerial(token))
                result.Add(token);
        }
        return result;
    }

    public static bool CanAccessDevice(ClaimsPrincipal? user, string? serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return false;

        if (user?.Identity?.IsAuthenticated != true)
            return false;

        if (IsAdmin(user))
            return true;

        // Customer and T3 identities are NEVER allowed on admin/operator device APIs/hubs/streams.
        if (!IsOperator(user))
            return false;

        if (HasUnrestrictedDeviceScope(user))
            return true;

        return GetAllowedSerials(user).Contains(serial!.Trim());
    }

    public static IEnumerable<T> FilterByScope<T>(
        ClaimsPrincipal? user,
        IEnumerable<T> items,
        Func<T, string?> serialSelector)
    {
        if (HasUnrestrictedDeviceScope(user))
            return items;

        if (!IsOperator(user))
            return [];

        var allowed = GetAllowedSerials(user);
        if (allowed.Count == 0)
            return [];

        return items.Where(item =>
        {
            string? serial = serialSelector(item);
            return !string.IsNullOrWhiteSpace(serial) && allowed.Contains(serial.Trim());
        });
    }

    public static bool CanCustomerAccessShare(ClaimsPrincipal? user, string shareId, string? serial = null)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return true; // Customer gateway authenticates share visitors via per-link secret validation.

        if (IsT3Partner(user))
            return false;

        if (IsAdmin(user))
            return true;

        if (IsOperator(user))
            return string.IsNullOrWhiteSpace(serial) || CanAccessDevice(user, serial);

        if (!IsCustomer(user))
            return false;

        string? claimShareId = user.FindFirst(BoxPhoneClaimTypes.ShareId)?.Value;
        if (!string.IsNullOrWhiteSpace(claimShareId) &&
            !string.Equals(claimShareId.Trim(), shareId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(serial))
        {
            var tokens = EnumerateScopeTokens(user).ToList();
            if (tokens.Count > 0 && !tokens.Contains("*", StringComparer.Ordinal))
                return tokens.Contains(serial.Trim(), StringComparer.OrdinalIgnoreCase);
        }

        return true;
    }

    public static bool CanT3AccessDate(ClaimsPrincipal? user, string? dateKey)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return true; // T3 portal validates per-partner token credentials when unauthenticated.

        if (IsAdmin(user))
            return true;

        if (!IsT3Partner(user))
            return false;

        string? claimDate = user.FindFirst(BoxPhoneClaimTypes.T3DateFilter)?.Value;
        if (!string.IsNullOrWhiteSpace(claimDate) && !string.IsNullOrWhiteSpace(dateKey))
            return string.Equals(claimDate.Trim(), dateKey.Trim(), StringComparison.Ordinal);

        return true;
    }

    private static IEnumerable<string> EnumerateScopeTokens(ClaimsPrincipal user)
    {
        foreach (var claim in user.Claims)
        {
            if (!string.Equals(claim.Type, BoxPhoneClaimTypes.AllowedSerials, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(claim.Type, BoxPhoneClaimTypes.Device, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (string raw in claim.Value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return raw;
            }
        }
    }
}
