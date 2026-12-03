// ===========================================================================
// BoxPhone.Server.Api — Per-device Shopee OTP Auth Session Endpoints
// ===========================================================================
using Microsoft.AspNetCore.Mvc;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Api;

public static class AuthSessionEndpoints
{
    public static void MapAuthSessionEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/devices")
            .RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin)
            .AddEndpointFilter(async (efiContext, next) =>
            {
                if (efiContext.HttpContext.Request.RouteValues.TryGetValue("serial", out var raw))
                {
                    string? serialStr = raw?.ToString();
                    if (!SecurityValidation.IsValidDeviceSerial(serialStr))
                        return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });
                    if (!DeviceAccessAuthorizer.CanAccessDevice(efiContext.HttpContext.User, serialStr))
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                return await next(efiContext);
            });

        grp.MapGet("/auth-sessions", (HttpContext ctx, ShopeeAuthSessionManager manager)
            => Results.Ok(DeviceAccessAuthorizer.FilterByScope(ctx.User, manager.GetAllSnapshots(), s => s.DeviceSerial).ToList()));

        grp.MapGet("/{serial}/auth-session", (string serial, ShopeeAuthSessionManager manager) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });

            return Results.Ok(manager.GetSnapshot(serial));
        });

        grp.MapGet("/{serial}/auth-session/post-login-ready", (string serial, ShopeeAuthSessionManager manager) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });

            var gate = manager.CheckPostLoginReady(serial);
            return Results.Ok(gate);
        });

        grp.MapPost("/{serial}/auth-session/start", async (
            string serial,
            [FromBody] StartAuthSessionRequest req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.StartSessionAsync(serial, req.AccountHint, req.Market, req.CorrelationId, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/otp-request", async (
            string serial,
            [FromBody] AuthCorrelationRequest? req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.BeginOtpRequestAsync(serial, req?.CorrelationId, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/otp-sent", async (
            string serial,
            [FromBody] MarkOtpSentRequest? req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.MarkOtpSentAsync(serial, req?.OtpTtlSeconds, req?.ResendCooldownSeconds, req?.CorrelationId, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/otp-verify", async (
            string serial,
            [FromBody] BeginOtpVerifyRequest? req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.BeginOtpVerificationAsync(serial, req?.OtpLength, req?.CorrelationId, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/complete", async (
            string serial,
            [FromBody] AuthCorrelationRequest? req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.CompleteAuthenticationAsync(serial, req?.CorrelationId, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/outcome", async (
            string serial,
            [FromBody] AuthProviderOutcomeRequest req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.RecordProviderOutcomeAsync(
                serial, req.ErrorCode, req.HttpStatusCode, req.Message, req.RetryAfterSeconds, req.CorrelationId, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/cancel", async (
            string serial,
            [FromBody] CancelAuthSessionRequest? req,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.CancelOrResetAsync(serial, resetToIdle: false, req?.Reason, ct);
            return ToHttpResult(res);
        });

        grp.MapPost("/{serial}/auth-session/reset", async (
            string serial,
            ShopeeAuthSessionManager manager,
            CancellationToken ct) =>
        {
            var res = await manager.CancelOrResetAsync(serial, resetToIdle: true, reason: null, ct);
            return ToHttpResult(res);
        });
    }

    private static IResult ToHttpResult(ShopeeAuthActionResult res) => res.StatusCode switch
    {
        200 => Results.Ok(res),
        400 => Results.BadRequest(res),
        409 => Results.Conflict(res),
        429 => Results.Json(res, statusCode: 429),
        _   => Results.Json(res, statusCode: res.StatusCode)
    };
}
