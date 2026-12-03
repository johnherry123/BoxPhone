// ===========================================================================
// BoxPhone.Server.Api — Workflow tools (validate / template / multi-device run)
//   GET  /api/workflow-tools/ops
//   GET  /api/workflow-tools/templates/shopee-buy
//   POST /api/workflow-tools/validate        { "workflowJson": "..." }
//   POST /api/workflow-tools/run             { "workflowId": "...", "serials": [...], "startAtGmt7": "20:00:00", "leadMs": 150 }
//   POST /api/workflow-tools/stop-all        { "serials": [...] }   (empty = every phone)
// ===========================================================================
using System.Text.Json;
using System.Text.Json.Serialization;
using BoxPhone.Runtime.Workflow;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Server.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BoxPhone.Server.Api;

public static class WorkflowToolEndpoints
{
    private static readonly JsonSerializerOptions OutJson = new()
    {
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented          = true,
    };

    public const string ShopeeBuyTemplate = """
    {
      "name": "shopee-buy-example",
      "targetApp": "shopee",
      "autoThink": true,
      "productionStealth": true,
      "lockWaitMs": 30000,
      "vars": { "keyword": "tai nghe bluetooth" },
      "steps": [
        { "op": "force_stop", "package": "com.shopee.vn", "label": "start clean" },
        { "op": "open_app",   "package": "com.shopee.vn" },
        { "op": "wait",       "ms": 6200 },
        { "op": "tap",        "x": 0.45, "y": 0.11, "label": "focus search" },
        { "op": "input_text", "text": "{{keyword}}" },
        { "op": "key",        "code": 66, "label": "Enter" },
        { "op": "wait",       "ms": 2800, "label": "results load" },
        { "op": "swipe",      "from": [0.5, 0.78], "to": [0.5, 0.40] },
        { "op": "tap",        "x": 0.27, "y": 0.45, "label": "first product" },
        { "op": "wait_until", "time": "20:00:00", "leadMs": 150, "label": "flash-sale start (GMT+7)" },
        { "op": "tap_repeat", "x": 0.70, "y": 0.93, "intervalMs": 120, "maxMs": 3500, "label": "Mua ngay" },
        { "op": "tap",        "x": 0.78, "y": 0.94, "idempotent": false, "label": "place order" }
      ]
    }
    """;

    public static void MapWorkflowToolEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/workflow-tools").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

        grp.MapGet("/ops", () => Results.Ok(WorkflowOps.All));

        grp.MapGet("/templates/shopee-buy", () => Results.Content(ShopeeBuyTemplate, "application/json"));

        grp.MapPost("/validate", ([FromBody] ValidateWorkflowRequest req) =>
        {
            var (def, errors) = WorkflowParser.Parse(req.WorkflowJson);
            return Results.Ok(new
            {
                valid  = def is not null,
                steps  = def?.Steps.Count ?? 0,
                errors
            });
        });

        grp.MapPost("/run", async (
            [FromBody] RunWorkflowRequest req,
            BoxPhoneDbContext db,
            DeviceActorSupervisor supervisor,
            ShopeeAuthSessionManager authSessions,
            DeviceControlLeaseManager leases,
            HttpContext httpCtx,
            CancellationToken ct) =>
        {
            var entity = await db.Workflows.AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == req.WorkflowId || w.Name == req.WorkflowId, ct);
            if (entity is null) return Results.NotFound(new { error = $"Workflow '{req.WorkflowId}' không tồn tại." });

            var (def, errors) = WorkflowParser.Parse(entity.JsonContent);
            if (def is null) return Results.BadRequest(new { error = "Workflow không hợp lệ.", errors });

            // Optional synchronized start for flash sales, staggered slightly per device to avoid identical millisecond bursts.
            bool addPerDeviceStagger = !string.IsNullOrWhiteSpace(req.StartAtGmt7);
            if (addPerDeviceStagger &&
                !WorkflowTime.TryParseGmt7(req.StartAtGmt7, DateTimeOffset.UtcNow, out _))
            {
                return Results.BadRequest(new { error = "startAtGmt7 không hợp lệ (yyyy-MM-ddTHH:mm:ss hoặc HH:mm:ss, GMT+7)." });
            }

            if (req.Serials is { Count: > 0 } && req.Serials.Any(s => !SecurityValidation.IsValidDeviceSerial(s)))
                return Results.BadRequest(new { error = "Danh sách chứa mã thiết bị (serial) không hợp lệ." });

            var serials = req.Serials is { Count: > 0 }
                ? req.Serials.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : DeviceAccessAuthorizer.FilterByScope(httpCtx.User, supervisor.GetAllSnapshots(), s => s.Serial)
                    .Select(s => s.Serial)
                    .ToList();

            if (req.Serials is { Count: > 0 } && serials.Any(s => !DeviceAccessAuthorizer.CanAccessDevice(httpCtx.User, s)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (serials.Count == 0 && !DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(httpCtx.User))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            string ownerId = httpCtx.Request.Headers["X-Operator-Id"].FirstOrDefault()
                          ?? httpCtx.User?.Identity?.Name
                          ?? "admin-default";

            var started = new List<string>();
            var missing = new List<string>();
            var blocked = new List<string>();
            int baseLeadMs = Math.Max(0, req.LeadMs ?? 150);
            foreach (string serial in serials)
            {
                if (authSessions.IsAutomationBlocked(serial) || !leases.CanControl(serial, ownerId))
                {
                    blocked.Add(serial);
                    continue;
                }

                var perDeviceDef = JsonSerializer.Deserialize<WorkflowDefinition>(
                    JsonSerializer.Serialize(def, OutJson),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? def;

                if (addPerDeviceStagger)
                {
                    int deviceJitter = serials.Count > 1 ? Random.Shared.Next(0, 350) : 0;
                    perDeviceDef.Steps.Insert(0, new WorkflowStep
                    {
                        Op = WorkflowOps.WaitUntil,
                        Time = req.StartAtGmt7,
                        LeadMs = Math.Max(0, baseLeadMs - deviceJitter),
                        Label = "synchronized start"
                    });
                }

                string json = JsonSerializer.Serialize(perDeviceDef, OutJson);
                bool ok = await supervisor.SendAsync(serial, new ActorMessage.StartWorkflow(entity.Id, json), ct);
                (ok ? started : missing).Add(serial);
            }

            if (started.Count == 0 && missing.Count == 0 && blocked.Count > 0)
            {
                return Results.Conflict(new
                {
                    error = "Thiết bị đang khóa tự động hóa do phiên OTP, cảnh báo F00/F01/CAPTCHA hoặc đang có khóa điều khiển.",
                    workflowId = entity.Id,
                    started,
                    notFound = missing,
                    blockedByAuthOrLock = blocked
                });
            }

            return Results.Accepted(value: new
            {
                workflowId = entity.Id,
                started,
                notFound = missing,
                blockedByAuthOrLock = blocked
            });
        });

        grp.MapPost("/stop-all", async (HttpContext httpCtx, [FromBody] StopWorkflowsRequest? req, DeviceActorSupervisor supervisor, CancellationToken ct) =>
        {
            if (req?.Serials is { Count: > 0 } && req.Serials.Any(s => !SecurityValidation.IsValidDeviceSerial(s)))
                return Results.BadRequest(new { error = "Danh sách chứa mã thiết bị (serial) không hợp lệ." });

            var serials = req?.Serials is { Count: > 0 }
                ? req.Serials.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : DeviceAccessAuthorizer.FilterByScope(httpCtx.User, supervisor.GetAllSnapshots(), s => s.Serial)
                    .Select(s => s.Serial)
                    .ToList();

            if (req?.Serials is { Count: > 0 } && serials.Any(s => !DeviceAccessAuthorizer.CanAccessDevice(httpCtx.User, s)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            foreach (string serial in serials)
                await supervisor.SendAsync(serial, new ActorMessage.StopWorkflow(), ct);
            return Results.Accepted(value: new { stopped = serials });
        });
    }

    public sealed record ValidateWorkflowRequest(string WorkflowJson);
    public sealed record RunWorkflowRequest(string WorkflowId, List<string>? Serials, string? StartAtGmt7, int? LeadMs);
    public sealed record StopWorkflowsRequest(List<string>? Serials);
}
