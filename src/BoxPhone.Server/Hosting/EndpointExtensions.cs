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
            string controllerId = ResolveWsControllerId(ctx);
            await relay.HandleAsync(ctx, serial, ct, controllerId: controllerId);
        }).RequireAuthorization();

        // Legacy endpoint kept for backward compat
        app.Map("/ws/video/{serial}", async (HttpContext ctx, string serial,
                                             VideoRelayService relay, CancellationToken ct) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            string controllerId = ResolveWsControllerId(ctx);
            await relay.HandleAsync(ctx, serial, ct, controllerId: controllerId);
        }).RequireAuthorization();

        app.MapHub<DeviceHub>("/hub/device").RequireAuthorization();
        app.MapHub<DeviceHub>("/hubs/device").RequireAuthorization();
        app.MapHub<TelemetryHub>("/hubs/telemetry").RequireAuthorization();
        app.MapPost("/api/auth/ws-ticket", () =>
            Results.Ok(new { ticket = WsTicketStore.IssueTicket(), expiresInSeconds = 30 })).RequireAuthorization();
        app.MapHealthChecks("/health");
        app.MapGet("/health/live", () => Results.Ok(new { status = "live", utc = DateTimeOffset.UtcNow }));
        app.MapGet("/health/ready", async (
            BoxPhone.Infrastructure.Persistence.DatabaseMaintenanceService maint,
            IVisionEngine vision,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var db = await maint.CheckIntegrityAsync(ct);
            bool yoloStub = vision is YoloOnnxVisionEngine y && y.IsStubMode;
            var payload = new
            {
                status = db.Healthy ? "ready" : "degraded",
                database = db,
                vision = new
                {
                    ffmpegAvailable = H264FrameDecoder.IsFfmpegAvailable,
                    yoloStubMode    = yoloStub
                },
                hardwareEnabled = config.GetValue("BoxPhone:HardwareEnabled", true)
            };
            return db.Healthy ? Results.Ok(payload) : Results.Json(payload, statusCode: 503);
        });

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
