// ===========================================================================
// BoxPhone.Server - HTTP middleware pipeline
// ===========================================================================
using Serilog;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Hosting;

public static class PipelineExtensions
{
    public static WebApplication UseBoxPhonePipeline(this WebApplication app)
    {
        app.UseSerilogRequestLogging();
        app.UseCors();

        // ── Hard OS-Port Isolation Gate for Public Customer Gateway (127.0.0.1:5216) ──
        // The public SSH reverse tunnel ONLY forwards to port 5216. Any attempt by an external
        // visitor to access Admin Studio (/index.html, /api/devices, /api/proxies, /api/shares, etc.)
        // on port 5216 is blocked right here before static files or API routing!
        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.LocalPort == 5216)
            {
                string p = ctx.Request.Path.Value ?? string.Empty;
                bool allowed =
                    p.StartsWith("/s/", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith("/api/customer/", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith("/ws/customer/", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith("/t3/", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith("/api/t3/", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith("/order-proofs/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, "/js/h264-player.js", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, "/watch.html", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, "/reconcile.html", StringComparison.OrdinalIgnoreCase);

                if (!allowed)
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    await ctx.Response.WriteAsync("BoxPhone Live Gateway: Vui lòng mở đúng đường dẫn xem máy đã được cấp quyền.");
                    return;
                }
            }
            await next();
        });

        // Serve wwwroot (index.html + css/ + js/) — no auth required for static assets
        app.UseDefaultFiles();   // maps "/" → "/index.html"
        app.UseStaticFiles();    // serves wwwroot/**

        // Run JWT authentication first, then ApiKeyMiddleware fallback (supports X-Api-Key,
        // ?api_key=, and ?access_token= for SignalR/WebSocket), before UseAuthorization.
        app.UseAuthentication();
        app.UseMiddleware<ApiKeyMiddleware>();
        app.UseAuthorization();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        return app;
    }
}
