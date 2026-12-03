// ===========================================================================
// BoxPhone.Server.Auth — DestructiveActionGuard
//
// Requires explicit caller confirmation before running destructive actions
// (device wipe/reset, database prune, order/proxy/share/template deletion).
// Accepts Confirmed=true in JSON payload, ?confirm=true query param, or
// X-Confirm-Destructive: true header.
// ===========================================================================
namespace BoxPhone.Server.Auth;

public static class DestructiveActionGuard
{
    public static bool IsConfirmed(HttpContext ctx, bool? bodyConfirmed = null)
    {
        if (bodyConfirmed == true)
            return true;

        string? qry = ctx.Request.Query["confirm"].FirstOrDefault();
        if (string.Equals(qry, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(qry, "1", StringComparison.Ordinal))
            return true;

        string? hdr = ctx.Request.Headers["X-Confirm-Destructive"].FirstOrDefault();
        return string.Equals(hdr, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(hdr, "1", StringComparison.Ordinal);
    }

    public static IResult ConfirmationRequired(string actionLabel)
        => Results.BadRequest(new
        {
            error = $"Thao tác '{actionLabel}' yêu cầu xác nhận rõ ràng (confirmed: true, ?confirm=true hoặc header X-Confirm-Destructive: true).",
            confirmationRequired = true
        });
}
