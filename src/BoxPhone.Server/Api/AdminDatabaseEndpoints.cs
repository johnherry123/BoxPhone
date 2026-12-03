// ===========================================================================
// BoxPhone.Server — Admin Database Integrity, Backup & Retention Endpoints
// ===========================================================================
using BoxPhone.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;

namespace BoxPhone.Server.Api;

public static class AdminDatabaseEndpoints
{
    public static void MapAdminDatabaseEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/admin/database").RequireAuthorization();

        grp.MapGet("/integrity", async (DatabaseMaintenanceService maint, CancellationToken ct) =>
        {
            var res = await maint.CheckIntegrityAsync(ct);
            return res.Healthy ? Results.Ok(res) : Results.Json(res, statusCode: 503);
        });

        grp.MapPost("/backup", async (
            DatabaseMaintenanceService maint,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            string backupDir = Path.Combine(env.ContentRootPath, "backups");
            var res = await maint.CreateBackupAsync(backupDir, ct);
            return res.Success ? Results.Ok(res) : Results.Problem(res.Message);
        });

        grp.MapPost("/prune", async (
            [FromBody] PruneDatabaseRequest? req,
            DatabaseMaintenanceService maint,
            CancellationToken ct) =>
        {
            int ipDays    = Math.Clamp(req?.IpHistoryRetentionDays ?? 30, 1, 3650);
            int auditDays = Math.Clamp(req?.ResetAuditRetentionDays ?? 90, 1, 3650);
            int tokenDays = Math.Clamp(req?.ExpiredTokenGraceDays ?? 7, 0, 365);
            var res = await maint.PruneExpiredDataAsync(ipDays, auditDays, tokenDays, ct);
            return Results.Ok(res);
        });
    }
}

public sealed record PruneDatabaseRequest(
    int IpHistoryRetentionDays  = 30,
    int ResetAuditRetentionDays = 90,
    int ExpiredTokenGraceDays   = 7);
