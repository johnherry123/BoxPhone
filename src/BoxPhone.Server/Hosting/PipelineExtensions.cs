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

        // Defensive browser security headers + block unauthenticated static access to /order-proofs/
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"]        = "SAMEORIGIN";
            ctx.Response.Headers["Referrer-Policy"]        = "no-referrer";

            string path = ctx.Request.Path.Value ?? string.Empty;
            if (path.StartsWith("/order-proofs/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/backups/", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".sqlite-wal", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".sqlite-shm", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync("Direct file access to protected BoxPhone assets or databases is forbidden.");
                return;
            }

            if (ctx.Connection.LocalPort == 5216)
            {
                bool allowed =
                    path.StartsWith("/s/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/api/customer/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/ws/customer/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/t3/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("/api/t3/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "/js/h264-player.js", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "/watch.html", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "/reconcile.html", StringComparison.OrdinalIgnoreCase);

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
