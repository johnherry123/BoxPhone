// ===========================================================================
// BoxPhone.Server — Program.cs (App Bootstrap + DI) — Phase 5 Production
// ===========================================================================
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using BoxPhone.Server.Api;
using BoxPhone.Server.Auth;
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Services;
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.IpVerification;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.File("logs/boxphone-.log", rollingInterval: RollingInterval.Day)
    .Enrich.FromLogContext()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Host.UseSerilog((ctx, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .WriteTo.Console()
        .WriteTo.File("logs/boxphone-.log", rollingInterval: RollingInterval.Day));

    // ---- Services --------------------------------------------------------

    // SQLite + EF Core — WAL interceptor applied on every connection open
    var sqliteWalInterceptor = new SqliteWalInterceptor();
    builder.Services.AddDbContext<BoxPhoneDbContext>(opts =>
        opts.UseSqlite(
                builder.Configuration.GetConnectionString("Default") ?? "Data Source=boxphone.db",
                sql => sql.CommandTimeout(30))
            .AddInterceptors(sqliteWalInterceptor));

    // Serialize enums as strings ("Idle", "RunningWorkflow", "CaptchaDetected") for WebUI & SignalR
    builder.Services.ConfigureHttpJsonOptions(opts =>
        opts.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

    // SignalR
    builder.Services.AddSignalR(opt =>
    {
        opt.MaximumReceiveMessageSize = 10 * 1024 * 1024;
        opt.EnableDetailedErrors      = builder.Environment.IsDevelopment();
    }).AddJsonProtocol(opts =>
        opts.PayloadSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

    // JWT Auth + ApiKey
    var jwtKey = builder.Configuration["Jwt:Key"] ?? "CHANGE_THIS_SECRET_KEY_MIN_32_CHARS!!";
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(opt =>
        {
            opt.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey        = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                ValidateIssuer          = false,
                ValidateAudience        = false
            };
            opt.Events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    // If Authorization: Bearer <val> carries a plain API key (not a 3-part JWS),
                    // skip JwtBearer parsing cleanly so ApiKeyMiddleware authenticates it without IDX14100 log noise.
                    var authHeader = ctx.Request.Headers.Authorization.ToString();
                    if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        var bearerVal = authHeader["Bearer ".Length..].Trim();
                        if (bearerVal.Count(c => c == '.') != 2)
                        {
                            ctx.NoResult();
                            return Task.CompletedTask;
                        }
                    }

                    var token = ctx.Request.Query["access_token"].ToString();
                    // Only pass 3-segment JWTs to JwtBearer; API keys in ?access_token=
                    // are handled by ApiKeyMiddleware so SignalR & WebSocket auth both work.
                    if (!string.IsNullOrEmpty(token) &&
                        token.Count(c => c == '.') == 2 &&
                        (ctx.HttpContext.Request.Path.StartsWithSegments("/hub") ||
                         ctx.HttpContext.Request.Path.StartsWithSegments("/hubs") ||
                         ctx.HttpContext.Request.Path.StartsWithSegments("/ws")))
                    {
                        ctx.Token = token;
                    }
                    return Task.CompletedTask;
                }
            };
        });

    builder.Services.AddAuthorization();

    // Core singletons
    builder.Services.AddSingleton<DeviceActorSupervisor>();
    builder.Services.AddSingleton<HumanizerEngine>();

    // Networking layer (register both concrete HardKillSwitch and IKillSwitch interface)
    builder.Services.AddSingleton<HardKillSwitch>();
    builder.Services.AddSingleton<IKillSwitch>(sp => sp.GetRequiredService<HardKillSwitch>());
    builder.Services.AddSingleton<IpAuditorService>();
    builder.Services.AddSingleton<PcUsbNetworkCoordinator>();

    // Use real USB ADB + scrcpy hardware factories in live server runs;
    // keep Null factories when running under xUnit WebApplicationFactory tests.
    bool isTestHost = AppDomain.CurrentDomain.GetAssemblies()
        .Any(a => a.GetName().Name?.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) == true);
    bool hardwareEnabled = builder.Configuration.GetValue<bool>("BoxPhone:HardwareEnabled", !isTestHost);

    if (hardwareEnabled)
    {
        builder.Services.AddSingleton<IUpstreamProxyFactory,  DatabaseUpstreamProxyFactory>();
        builder.Services.AddSingleton<IDeviceTransportFactory, RealDeviceTransportFactory>();
        builder.Services.AddHostedService<ProxyAutoRotationService>();
    }
    else
    {
        builder.Services.AddSingleton<IDeviceTransportFactory, NullDeviceTransportFactory>();
        builder.Services.AddSingleton<IUpstreamProxyFactory,  NullUpstreamProxyFactory>();
    }

    // Hosted services (never stop Kestrel host if a transient USB/ADB exception occurs)
    builder.Services.Configure<HostOptions>(opts =>
        opts.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
    builder.Services.AddHostedService<DeviceFleetManager>();
    builder.Services.AddHostedService<TelemetryBroadcastService>();

    // Server services
    builder.Services.AddSingleton<VideoRelayService>();
    builder.Services.AddSingleton<AlertDispatcher>();
    builder.Services.AddSingleton<PublicShareTunnelService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PublicShareTunnelService>());

    builder.Services.AddCors(opt =>
        opt.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
    builder.Services.AddHealthChecks();

    var app = builder.Build();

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
                string.Equals(p, "/js/h264-player.js", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "/watch.html", StringComparison.OrdinalIgnoreCase);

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

    // Endpoints
    app.MapDeviceEndpoints();
    app.MapProxyEndpoints();
    app.MapShareEndpoints();

    // /ws/stream/{serial} — full H.264 multiplexer with 9-byte control receive
    app.Map("/ws/stream/{serial}", async (HttpContext ctx, string serial,
                                          VideoRelayService relay, CancellationToken ct) =>
        await relay.HandleAsync(ctx, serial, ct)).RequireAuthorization();

    // Legacy endpoint kept for backward compat
    app.Map("/ws/video/{serial}", async (HttpContext ctx, string serial,
                                         VideoRelayService relay, CancellationToken ct) =>
        await relay.HandleAsync(ctx, serial, ct)).RequireAuthorization();

    app.MapHub<DeviceHub>("/hub/device").RequireAuthorization();
    app.MapHub<TelemetryHub>("/hubs/telemetry").RequireAuthorization();
    app.MapHealthChecks("/health");

    // Ensure DB + WAL on startup, plus non-destructive column migrations for existing boxphone.db
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        db.Database.EnsureCreated();

        string[] migrations =
        [
            "CREATE TABLE IF NOT EXISTS ShareLinks (Id TEXT NOT NULL PRIMARY KEY, SecretKey TEXT NOT NULL, CustomerName TEXT NOT NULL, AllowedSerialsCsv TEXT NOT NULL, AllowControl INTEGER NOT NULL DEFAULT 0, IsActive INTEGER NOT NULL DEFAULT 1, ExpiresUtc TEXT NULL, CreatedUtc TEXT NOT NULL);",
            "ALTER TABLE Devices ADD COLUMN NetworkMode TEXT NOT NULL DEFAULT 'pc-direct';",
            "ALTER TABLE Devices ADD COLUMN LastKnownIsp TEXT;",
            "ALTER TABLE Devices ADD COLUMN LastKnownTimezone TEXT;",
            "ALTER TABLE ProxyProfiles ADD COLUMN AutoRotateMinutes INTEGER NOT NULL DEFAULT 0;",
            "ALTER TABLE ProxyProfiles ADD COLUMN LastPublicIp TEXT;",
            "ALTER TABLE ProxyProfiles ADD COLUMN LastIsp TEXT;",
            "ALTER TABLE ProxyProfiles ADD COLUMN LastTimezone TEXT;",
            "ALTER TABLE ProxyProfiles ADD COLUMN IsHealthy INTEGER NOT NULL DEFAULT 1;",
            "ALTER TABLE ProxyProfiles ADD COLUMN LastRotatedUtc TEXT;",
            "ALTER TABLE ShareLinks ADD COLUMN SecretKeyHash TEXT NOT NULL DEFAULT '';"
        ];
        foreach (string sql in migrations)
        {
            try { db.Database.ExecuteSqlRaw(sql); }
            catch { /* column already exists */ }
        }
    }

    Log.Information("BoxPhone Server starting — Phase 5 Production.");
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "BoxPhone Server startup failed.");
}
finally
{
    Log.CloseAndFlush();
}

// Required for WebApplicationFactory<Program> in integration tests
public partial class Program { }

// ---------------------------------------------------------------------------
// Null/stub factory implementations — no ADB daemon required at startup
// ---------------------------------------------------------------------------

/// <summary>Returns empty device list — fleet starts empty, discovers at runtime.</summary>
internal sealed class NullDeviceTransportFactory : IDeviceTransportFactory
{
    public ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct)
        => ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct)
        => throw new NotSupportedException(
            "NullDeviceTransportFactory: cannot create transport — register a real factory.");
}
/// <summary>Returns a no-op upstream proxy — real proxy is loaded from DB profile.</summary>
internal sealed class NullUpstreamProxyFactory : IUpstreamProxyFactory
{
    public IUpstreamProxy Create(string deviceSerial)
        => new NullUpstreamProxy();
}

internal sealed class NullUpstreamProxy : IUpstreamProxy
{
    public ProxyType Type          => ProxyType.ExternalSocks5;
    public string    LocalBindIp   => "127.0.0.1";
    public int       LocalBindPort => 0;

    public ValueTask<System.Net.Sockets.Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
        => throw new NotSupportedException("NullUpstreamProxy: not connected.");

    public ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct)
        => ValueTask.FromResult(new IpRotationResult(
            false, string.Empty, string.Empty, string.Empty,
            string.Empty, false, 0, string.Empty, "NullProxy"));

    public ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct)
        => ValueTask.FromResult("0.0.0.0");
}
