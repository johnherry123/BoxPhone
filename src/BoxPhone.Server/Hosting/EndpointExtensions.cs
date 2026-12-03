// ===========================================================================
// BoxPhone.Server - Endpoint, hub and websocket mapping
// ===========================================================================
using BoxPhone.Server.Api;
using BoxPhone.Server.Auth;
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Services;

namespace BoxPhone.Server.Hosting;

public static class EndpointExtensions
{
    public static WebApplication MapBoxPhoneEndpoints(this WebApplication app)
    {
        app.MapDeviceEndpoints();
        app.MapProxyEndpoints();
        app.MapShareEndpoints();
        app.MapOrderEndpoints();
        app.MapWorkflowToolEndpoints();
        app.MapSessionResetEndpoints();
        app.MapAuthSessionEndpoints();
        app.MapAdminDatabaseEndpoints();

        // /ws/stream/{serial} — full H.264 multiplexer with 9-byte control receive
        app.Map("/ws/stream/{serial}", async (HttpContext ctx, string serial,
                                              VideoRelayService relay, CancellationToken ct) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            string controllerId = ResolveWsControllerId(ctx);
            await relay.HandleAsync(ctx, serial, ct, controllerId: controllerId);
        }).RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

        // Legacy endpoint kept for backward compat
        app.Map("/ws/video/{serial}", async (HttpContext ctx, string serial,
                                             VideoRelayService relay, CancellationToken ct) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            string controllerId = ResolveWsControllerId(ctx);
            await relay.HandleAsync(ctx, serial, ct, controllerId: controllerId);
        }).RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

        app.MapHub<DeviceHub>("/hub/device").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);
        app.MapHub<DeviceHub>("/hubs/device").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);
        app.MapHub<TelemetryHub>("/hubs/telemetry").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);
        app.MapPost("/api/auth/ws-ticket", (HttpContext ctx) =>
            Results.Ok(new { ticket = WsTicketStore.IssueTicket(ctx.User), expiresInSeconds = 30 }))
            .RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);
        app.MapHealthChecks("/health");
        app.MapGet("/health/live", () => Results.Ok(new { status = "live", utc = DateTimeOffset.UtcNow }));
        app.MapGet("/health/ready", async (SystemReadinessEvaluator evaluator, CancellationToken ct) =>
        {
            var report = await evaluator.EvaluateAsync(ct);
            var payload = new
            {
                status   = report.Status,
                database = report.Database,
                vision   = new
                {
                    ffmpegAvailable    = report.FfmpegAvailable,
                    yoloStubMode       = report.YoloStubMode,
                    paddleOcrAvailable = report.PaddleOcrAvailable
                },
                hardware = new
                {
                    enabled          = report.HardwareEnabled,
                    connectedDevices = report.ConnectedDevices
                },
                hardwareEnabled     = report.HardwareEnabled,
                backgroundServices  = report.BackgroundServices,
                unavailableFeatures = report.UnavailableFeatures,
                dependencies        = report.Dependencies.Select(d => new
                {
                    d.Name,
                    d.Available,
                    d.RequiredForFullMode,
                    d.Status,
                    d.Detail
                })
            };
            return Results.Json(payload, statusCode: report.HttpStatusCode);
        });

        app.MapGet("/api/system/dependencies", async (SystemReadinessEvaluator evaluator, CancellationToken ct) =>
        {
            var report = await evaluator.EvaluateAsync(ct);
            return Results.Json(report, statusCode: report.HttpStatusCode);
        }).RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

        return app;
    }

    private static string ResolveWsControllerId(HttpContext ctx)
    {
        string? explicitId = ctx.Request.Query["clientId"].FirstOrDefault()
                          ?? ctx.Request.Headers["X-Operator-Id"].FirstOrDefault()
                          ?? ctx.User?.Identity?.Name;
        return string.IsNullOrWhiteSpace(explicitId) ? "admin-default" : explicitId.Trim();
    }
}
