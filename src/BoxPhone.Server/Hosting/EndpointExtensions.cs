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

        // /ws/stream/{serial} — full H.264 multiplexer with 9-byte control receive
        app.Map("/ws/stream/{serial}", async (HttpContext ctx, string serial,
                                              VideoRelayService relay, CancellationToken ct) =>
            await relay.HandleAsync(ctx, serial, ct)).RequireAuthorization();

        // Legacy endpoint kept for backward compat
        app.Map("/ws/video/{serial}", async (HttpContext ctx, string serial,
                                             VideoRelayService relay, CancellationToken ct) =>
            await relay.HandleAsync(ctx, serial, ct)).RequireAuthorization();

        app.MapHub<DeviceHub>("/hub/device").RequireAuthorization();
        app.MapHub<DeviceHub>("/hubs/device").RequireAuthorization();
        app.MapHub<TelemetryHub>("/hubs/telemetry").RequireAuthorization();
        app.MapPost("/api/auth/ws-ticket", () =>
            Results.Ok(new { ticket = WsTicketStore.IssueTicket(), expiresInSeconds = 30 })).RequireAuthorization();
        app.MapHealthChecks("/health");

        return app;
    }
}
