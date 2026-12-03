// ===========================================================================
// BoxPhone.Server.Api — Session Reset & Approved Profile Template Endpoints
// ===========================================================================
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Server.Api;

public static class SessionResetEndpoints
{
    public static void MapSessionResetEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/session-reset").RequireAuthorization();

        // GET /api/session-reset/templates — List all approved/pending profile templates + APK repo status
        grp.MapGet("/templates", async (
            BoxPhoneDbContext db,
            DeviceSessionResetOrchestrator orchestrator,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var templates = (await db.ApprovedProfileTemplates.AsNoTracking().ToListAsync(ct))
                .OrderByDescending(t => t.IsApproved)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var apkPackages = orchestrator.ListAvailableApkPackages(config);
            return Results.Ok(new { templates, apkPackages });
        });

        // POST /api/session-reset/templates — Create new profile template
        grp.MapPost("/templates", async (
            [FromBody] UpsertProfileTemplateRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "Tên cấu hình không được để trống." });

            string sanitizedPackages = string.Join(",",
                (string.IsNullOrWhiteSpace(req.TargetPackagesCsv) ? "com.shopee.vn" : req.TargetPackagesCsv)
                    .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                    .Select(AdbSessionResetHardwareOperations.SanitizePackageName)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(sanitizedPackages))
                return Results.BadRequest(new { error = "TargetPackagesCsv không chứa mã gói Android hợp lệ." });

            bool approved = req.IsApproved ?? true;
            var entity = new ApprovedProfileTemplateEntity
            {
                Id                          = Guid.NewGuid().ToString("N")[..12],
                Name                        = req.Name.Trim(),
                IsApproved                  = approved,
                TargetPackagesCsv           = sanitizedPackages,
                Locale                      = string.IsNullOrWhiteSpace(req.Locale) ? "vi-VN" : req.Locale.Trim(),
                DefaultTimezone             = string.IsNullOrWhiteSpace(req.DefaultTimezone) ? "Asia/Ho_Chi_Minh" : req.DefaultTimezone.Trim(),
                RotateSsaidAndGaid          = req.RotateSsaidAndGaid ?? true,
                ClearWebViewAndClipboard    = req.ClearWebViewAndClipboard ?? true,
                ForceReinstallApks          = req.ForceReinstallApks ?? false,
                AutoResetAfterOrderCaptured = req.AutoResetAfterOrderCaptured ?? false,
                ApprovedBy                  = approved ? "Admin" : null,
                ApprovedUtc                 = approved ? DateTimeOffset.UtcNow : null,
                CreatedUtc                  = DateTimeOffset.UtcNow
            };

            db.ApprovedProfileTemplates.Add(entity);
            await db.SaveChangesAsync(ct);
            return Results.Ok(entity);
        });

        // PUT /api/session-reset/templates/{id} — Update or Approve/Revoke template
        grp.MapPut("/templates/{id}", async (
            string id,
            [FromBody] UpsertProfileTemplateRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var entity = await db.ApprovedProfileTemplates.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();

            if (!string.IsNullOrWhiteSpace(req.Name))
                entity.Name = req.Name.Trim();
            if (!string.IsNullOrWhiteSpace(req.TargetPackagesCsv))
            {
                string sanitized = string.Join(",",
                    req.TargetPackagesCsv
                        .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                        .Select(AdbSessionResetHardwareOperations.SanitizePackageName)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(sanitized))
                    return Results.BadRequest(new { error = "TargetPackagesCsv không chứa mã gói Android hợp lệ." });
                entity.TargetPackagesCsv = sanitized;
            }
            if (!string.IsNullOrWhiteSpace(req.Locale))
                entity.Locale = req.Locale.Trim();
            if (!string.IsNullOrWhiteSpace(req.DefaultTimezone))
                entity.DefaultTimezone = req.DefaultTimezone.Trim();
            if (req.RotateSsaidAndGaid.HasValue)
                entity.RotateSsaidAndGaid = req.RotateSsaidAndGaid.Value;
            if (req.ClearWebViewAndClipboard.HasValue)
                entity.ClearWebViewAndClipboard = req.ClearWebViewAndClipboard.Value;
            if (req.ForceReinstallApks.HasValue)
                entity.ForceReinstallApks = req.ForceReinstallApks.Value;
            if (req.AutoResetAfterOrderCaptured.HasValue)
                entity.AutoResetAfterOrderCaptured = req.AutoResetAfterOrderCaptured.Value;
            if (req.IsApproved.HasValue)
            {
                entity.IsApproved  = req.IsApproved.Value;
                entity.ApprovedBy  = req.IsApproved.Value ? "Admin" : null;
                entity.ApprovedUtc = req.IsApproved.Value ? DateTimeOffset.UtcNow : null;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(entity);
        });

        // DELETE /api/session-reset/templates/{id}
        grp.MapDelete("/templates/{id}", async (string id, BoxPhoneDbContext db, CancellationToken ct) =>
        {
            if (string.Equals(id, DeviceSessionResetOrchestrator.DefaultApprovedTemplateId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, DeviceSessionResetOrchestrator.FullReinstallTemplateId, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Không thể xóa cấu hình mặc định hệ thống." });

            var entity = await db.ApprovedProfileTemplates.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();
            db.ApprovedProfileTemplates.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // GET /api/session-reset/apk-packages — Scan tools/apks/*
        grp.MapGet("/apk-packages", (DeviceSessionResetOrchestrator orchestrator, IConfiguration config) =>
            Results.Ok(orchestrator.ListAvailableApkPackages(config)));

        // GET /api/session-reset/progress — Live progress across all devices
        grp.MapGet("/progress", (DeviceSessionResetOrchestrator orchestrator) =>
            Results.Ok(orchestrator.GetAllProgress()));

        // GET /api/session-reset/audits?serial=...&limit=50
        grp.MapGet("/audits", async (
            [FromQuery] string? serial,
            [FromQuery] int? limit,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            int take = Math.Clamp(limit ?? 50, 1, 250);
            var q = db.SessionResetAudits.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(serial))
            {
                string s = serial.Trim();
                q = q.Where(a => a.DeviceSerial == s);
            }
            var rows = await q
                .OrderByDescending(a => a.Id)
                .Take(take)
                .ToListAsync(ct);
            return Results.Ok(rows);
        });

        // POST /api/devices/{serial}/reset-session — Trigger 6-Step Session Reset on a single phone
        app.MapPost("/api/devices/{serial}/reset-session", async (
            string serial,
            [FromBody] SessionResetRequest? req,
            DeviceSessionResetOrchestrator orchestrator,
            IHostApplicationLifetime lifetime) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });

            var outcome = await orchestrator.ExecuteResetAsync(serial, req, lifetime.ApplicationStopping);
            return Results.Ok(outcome);
        }).RequireAuthorization();

        // PUT /api/devices/{serial}/session-policy — Configure template & AutoResetAfterOrderCaptured per device
        app.MapPut("/api/devices/{serial}/session-policy", async (
            string serial,
            [FromBody] UpdateDeviceSessionPolicyRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });

            var dev = await db.Devices.FindAsync([serial.Trim()], ct);
            if (dev is null) return Results.NotFound();

            if (req.ApprovedTemplateId is not null)
                dev.ApprovedTemplateId = string.IsNullOrWhiteSpace(req.ApprovedTemplateId) ? null : req.ApprovedTemplateId.Trim();
            if (req.AutoResetAfterOrderCaptured.HasValue)
                dev.AutoResetAfterOrderCaptured = req.AutoResetAfterOrderCaptured.Value;

            await db.SaveChangesAsync(ct);
            return Results.Ok(new
            {
                serial                      = dev.Serial,
                approvedTemplateId          = dev.ApprovedTemplateId,
                autoResetAfterOrderCaptured = dev.AutoResetAfterOrderCaptured
            });
        }).RequireAuthorization();

        // POST /api/devices/batch-reset-session — Trigger parallel 6-step reset across multiple phones
        app.MapPost("/api/devices/batch-reset-session", async (
            [FromBody] BatchSessionResetRequest req,
            DeviceSessionResetOrchestrator orchestrator,
            IHostApplicationLifetime lifetime) =>
        {
            if (req.Serials is not { Count: > 0 })
                return Results.BadRequest(new { error = "Danh sách thiết bị cần chuyển phiên trống." });

            var tasks = req.Serials
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(s => orchestrator.ExecuteResetAsync(
                    s,
                    new SessionResetRequest(TemplateId: req.TemplateId, TriggerSource: "Batch"),
                    lifetime.ApplicationStopping));

            var outcomes = await Task.WhenAll(tasks);
            return Results.Ok(new
            {
                total     = outcomes.Length,
                succeeded = outcomes.Count(o => o.Success),
                failed    = outcomes.Count(o => !o.Success),
                results   = outcomes
            });
        }).RequireAuthorization();
    }
}
