// ===========================================================================
// BoxPhone.Server.Api — Session Reset & Approved Profile Template Endpoints
// ===========================================================================
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Api;

public static class SessionResetEndpoints
{
    public static void MapSessionResetEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/session-reset").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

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

            if (req.RotateSsaidAndGaid == true)
            {
                return Results.BadRequest(new
                {
                    error = "Không hỗ trợ bật RotateSsaidAndGaid (thay đổi định danh hệ thống bị vô hiệu hóa theo chính sách tuân thủ nền tảng)."
                });
            }

            bool approved = req.IsApproved ?? true;
            var entity = new ApprovedProfileTemplateEntity
            {
                Id                          = Guid.NewGuid().ToString("N")[..12],
                Name                        = req.Name.Trim(),
                IsApproved                  = approved,
                TargetPackagesCsv           = sanitizedPackages,
                Locale                      = string.IsNullOrWhiteSpace(req.Locale) ? "vi-VN" : req.Locale.Trim(),
                DefaultTimezone             = string.IsNullOrWhiteSpace(req.DefaultTimezone) ? "Asia/Ho_Chi_Minh" : req.DefaultTimezone.Trim(),
                RotateSsaidAndGaid          = false,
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
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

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
            if (req.RotateSsaidAndGaid == true)
            {
                return Results.BadRequest(new
                {
                    error = "Không hỗ trợ bật RotateSsaidAndGaid (thay đổi định danh hệ thống bị vô hiệu hóa theo chính sách tuân thủ nền tảng)."
                });
            }
            if (!string.IsNullOrWhiteSpace(req.Locale))
                entity.Locale = req.Locale.Trim();
            if (!string.IsNullOrWhiteSpace(req.DefaultTimezone))
                entity.DefaultTimezone = req.DefaultTimezone.Trim();
            entity.RotateSsaidAndGaid = false;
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
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // DELETE /api/session-reset/templates/{id}
        grp.MapDelete("/templates/{id}", async (HttpContext ctx, string id, BoxPhoneDbContext db, CancellationToken ct) =>
        {
            if (!DestructiveActionGuard.IsConfirmed(ctx))
                return DestructiveActionGuard.ConfirmationRequired("Xóa mẫu cấu hình thiết bị");

            if (string.Equals(id, DeviceSessionResetOrchestrator.DefaultApprovedTemplateId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, DeviceSessionResetOrchestrator.FullReinstallTemplateId, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Không thể xóa cấu hình mặc định hệ thống." });

            var entity = await db.ApprovedProfileTemplates.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();
            db.ApprovedProfileTemplates.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // GET /api/session-reset/apk-packages — Scan tools/apks/*
        grp.MapGet("/apk-packages", (DeviceSessionResetOrchestrator orchestrator, IConfiguration config) =>
            Results.Ok(orchestrator.ListAvailableApkPackages(config)));

        // GET /api/session-reset/progress — Live progress across allowed devices
        grp.MapGet("/progress", (HttpContext ctx, DeviceSessionResetOrchestrator orchestrator) =>
            Results.Ok(DeviceAccessAuthorizer.FilterByScope(ctx.User, orchestrator.GetAllProgress(), p => p.Serial).ToList()));

        // GET /api/session-reset/audits?serial=...&limit=50
        grp.MapGet("/audits", async (
            HttpContext ctx,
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
                if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, s))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                q = q.Where(a => a.DeviceSerial == s);
            }
            else if (!DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User))
            {
                var allowed = DeviceAccessAuthorizer.GetAllowedSerials(ctx.User).ToList();
                if (allowed.Count == 0)
                    return Results.Ok(Array.Empty<SessionResetAuditEntity>());
                q = q.Where(a => allowed.Contains(a.DeviceSerial));
            }
            var rows = await q
                .OrderByDescending(a => a.Id)
                .Take(take)
                .ToListAsync(ct);
            return Results.Ok(rows);
        });

        // POST /api/devices/{serial}/reset-session — Trigger 6-Step Session Reset on a single phone
        app.MapPost("/api/devices/{serial}/reset-session", async (
            HttpContext ctx,
            string serial,
            [FromBody] SessionResetRequest? req,
            DeviceSessionResetOrchestrator orchestrator,
            IHostApplicationLifetime lifetime) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });
            if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!DestructiveActionGuard.IsConfirmed(ctx, req?.Confirmed))
                return DestructiveActionGuard.ConfirmationRequired($"Xóa & đặt lại phiên cho thiết bị {serial}");
            if (!SessionResetPurpose.TryNormalize(req?.ResetPurpose, out string purpose))
                return Results.BadRequest(new { error = "ResetPurpose không hợp lệ (chỉ hỗ trợ Maintenance, PrivacyWipe, AuthorizedHandover)." });

            var normalizedReq = (req ?? new SessionResetRequest()) with { ResetPurpose = purpose, Confirmed = true };
            var outcome = await orchestrator.ExecuteResetAsync(serial, normalizedReq, lifetime.ApplicationStopping);
            return Results.Ok(outcome);
        }).RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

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
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // POST /api/devices/batch-reset-session — Trigger parallel 6-step reset across multiple phones
        app.MapPost("/api/devices/batch-reset-session", async (
            HttpContext ctx,
            [FromBody] BatchSessionResetRequest req,
            DeviceSessionResetOrchestrator orchestrator,
            IHostApplicationLifetime lifetime) =>
        {
            if (req.Serials is not { Count: > 0 })
                return Results.BadRequest(new { error = "Danh sách thiết bị cần chuyển phiên trống." });

            var targetSerials = req.Serials
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (targetSerials.Any(s => !SecurityValidation.IsValidDeviceSerial(s)))
                return Results.BadRequest(new { error = "Danh sách chứa serial thiết bị không hợp lệ." });
            if (targetSerials.Any(s => !DeviceAccessAuthorizer.CanAccessDevice(ctx.User, s)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!DestructiveActionGuard.IsConfirmed(ctx, req.Confirmed))
                return DestructiveActionGuard.ConfirmationRequired($"Xóa & đặt lại phiên hàng loạt ({targetSerials.Count} thiết bị)");
            if (!SessionResetPurpose.TryNormalize(req.ResetPurpose, out string batchPurpose))
                return Results.BadRequest(new { error = "ResetPurpose không hợp lệ (chỉ hỗ trợ Maintenance, PrivacyWipe, AuthorizedHandover)." });

            var tasks = targetSerials
                .Select(s => orchestrator.ExecuteResetAsync(
                    s,
                    new SessionResetRequest(
                        TemplateId:    req.TemplateId,
                        TriggerSource: "Batch",
                        ResetPurpose:  batchPurpose,
                        Confirmed:     true),
                    lifetime.ApplicationStopping));

            var outcomes = await Task.WhenAll(tasks);
            return Results.Ok(new
            {
                total     = outcomes.Length,
                succeeded = outcomes.Count(o => o.Success),
                failed    = outcomes.Count(o => !o.Success),
                results   = outcomes
            });
        }).RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);
    }
}
