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
using BoxPhone.Server.Orders;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Server.Services;
using BoxPhone.Server.SessionReset;
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Runtime.Workflow;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.IpVerification;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.File("logs/boxphone-.log", rollingInterval: RollingInterval.Day, shared: true)
    .Enrich.FromLogContext()
    .CreateLogger();

bool isTestHost = AppDomain.CurrentDomain.GetAssemblies()
    .Any(a => a.GetName().Name?.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) == true);

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Host.UseSerilog((ctx, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .WriteTo.Console()
        .WriteTo.File("logs/boxphone-.log", rollingInterval: RollingInterval.Day, shared: true),
        preserveStaticLogger: true);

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
    if (!builder.Environment.IsDevelopment() && !isTestHost)
        SecretGuard.EnsureSafe(jwtKey, builder.Configuration["Auth:ApiKey"]);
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
    bool hardwareEnabled = builder.Configuration.GetValue<bool>("BoxPhone:HardwareEnabled", !isTestHost);

    if (hardwareEnabled)
    {
        builder.Services.AddSingleton<IUpstreamProxyFactory,  DatabaseUpstreamProxyFactory>();
        builder.Services.AddSingleton<IDeviceTransportFactory, RealDeviceTransportFactory>();
        builder.Services.AddHostedService<ProxyAutoRotationService>();
        builder.Services.AddHostedService<ReverseTunnelWatchdog>();
        builder.Services.AddHostedService<DeviceClockSyncService>();
        builder.Services.AddSingleton<IHumanizerEngine>(sp => sp.GetRequiredService<HumanizerEngine>());
        builder.Services.AddSingleton<IWorkflowTransportBridge, ScrcpyWorkflowTransportBridge>();
        builder.Services.AddSingleton<IWorkflowDeviceOps, StealthWorkflowDeviceOps>();
        builder.Services.AddSingleton<IWorkflowRunner, WorkflowEngine>();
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

    // Shopee Order Capture, Carrier Tracking, T3 Reconciliation & 6-Step Session Reset
    builder.Services.AddSingleton<CarrierTrackingClient>();
    builder.Services.AddSingleton<OrderExcelAndT3Service>();
    builder.Services.AddSingleton<OrderExportAndT3Service>();
    builder.Services.AddSingleton<DeviceSessionResetOrchestrator>();
    builder.Services.AddSingleton<OrderCaptureCoordinator>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderCaptureCoordinator>());
    builder.Services.AddSingleton<OrderTrackingBackgroundService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderTrackingBackgroundService>());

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

    // Endpoints
    app.MapDeviceEndpoints();
    app.MapProxyEndpoints();
    app.MapShareEndpoints();
    app.MapOrderEndpoints();
    app.MapWorkflowToolEndpoints();
    app.MapSessionResetEndpoints();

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

    // Ensure DB + WAL on startup, plus non-destructive column migrations for existing boxphone.db
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        db.Database.EnsureCreated();

        string[] ddlStatements =
        [
            "CREATE TABLE IF NOT EXISTS ShareLinks (Id TEXT NOT NULL PRIMARY KEY, SecretKey TEXT NOT NULL, CustomerName TEXT NOT NULL, AllowedSerialsCsv TEXT NOT NULL, AllowControl INTEGER NOT NULL DEFAULT 0, IsActive INTEGER NOT NULL DEFAULT 1, ExpiresUtc TEXT NULL, CreatedUtc TEXT NOT NULL);",
            "CREATE TABLE IF NOT EXISTS ShopeeAccounts (Id TEXT NOT NULL PRIMARY KEY, Username TEXT NOT NULL, AssignedDeviceSerial TEXT NULL, UpdatedUtc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS IX_ShopeeAccounts_AssignedDeviceSerial ON ShopeeAccounts (AssignedDeviceSerial);",
            "CREATE TABLE IF NOT EXISTS ShopeeOrders (OrderSn TEXT NOT NULL PRIMARY KEY, TrackingNumber TEXT NULL, CarrierCode TEXT NOT NULL DEFAULT '', DeviceSerial TEXT NOT NULL DEFAULT '', AccountUsername TEXT NOT NULL DEFAULT '', ExitProxyIp TEXT NOT NULL DEFAULT '', OrderDateKey TEXT NOT NULL, Status INTEGER NOT NULL DEFAULT 0, RawStatusText TEXT NOT NULL DEFAULT '', IsFinalState INTEGER NOT NULL DEFAULT 0, SyncedToT3 INTEGER NOT NULL DEFAULT 0, T3ReconcileStatus TEXT NOT NULL DEFAULT 'Pending', ProofImagePath TEXT NULL, CreatedUtc TEXT NOT NULL, LastCheckedUtc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS IX_ShopeeOrders_OrderDateKey_Status_DeviceSerial ON ShopeeOrders (OrderDateKey, Status, DeviceSerial);",
            "CREATE TABLE IF NOT EXISTS T3ReconcileTokens (Id TEXT NOT NULL PRIMARY KEY, PartnerName TEXT NOT NULL, TokenHash TEXT NOT NULL, DateFilter TEXT NULL, IsActive INTEGER NOT NULL DEFAULT 1, ExpiresUtc TEXT NOT NULL, CreatedUtc TEXT NOT NULL);",
            "CREATE TABLE IF NOT EXISTS ApprovedProfileTemplates (Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL, IsApproved INTEGER NOT NULL DEFAULT 0, TargetPackagesCsv TEXT NOT NULL DEFAULT 'com.shopee.vn', Locale TEXT NOT NULL DEFAULT 'vi-VN', DefaultTimezone TEXT NOT NULL DEFAULT 'Asia/Ho_Chi_Minh', RotateSsaidAndGaid INTEGER NOT NULL DEFAULT 1, ClearWebViewAndClipboard INTEGER NOT NULL DEFAULT 1, ForceReinstallApks INTEGER NOT NULL DEFAULT 0, AutoResetAfterOrderCaptured INTEGER NOT NULL DEFAULT 0, ApprovedBy TEXT NULL, ApprovedUtc TEXT NULL, CreatedUtc TEXT NOT NULL);",
            "CREATE TABLE IF NOT EXISTS SessionResetAudits (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, DeviceSerial TEXT NOT NULL, TemplateId TEXT NOT NULL, TemplateName TEXT NOT NULL, TriggerSource TEXT NOT NULL, FinalizedOrderSn TEXT NULL, OldIp TEXT NOT NULL, NewIp TEXT NOT NULL, NewIsp TEXT NOT NULL, SyncedTimezone TEXT NOT NULL, ReinstalledPackagesCsv TEXT NOT NULL, PlayStoreInstallerVerified INTEGER NOT NULL DEFAULT 0, InDeviceIpVerified INTEGER NOT NULL DEFAULT 0, AppLaunchAndFrameVerified INTEGER NOT NULL DEFAULT 0, Success INTEGER NOT NULL DEFAULT 0, FailedStep INTEGER NOT NULL DEFAULT 0, FailureReason TEXT NULL, DurationMs INTEGER NOT NULL DEFAULT 0, StartedUtc TEXT NOT NULL, CompletedUtc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS IX_SessionResetAudits_DeviceSerial_StartedUtc ON SessionResetAudits (DeviceSerial, StartedUtc);"
        ];
        foreach (string sql in ddlStatements)
        {
            db.Database.ExecuteSqlRaw(sql);
        }

        // Non-destructive column migrations checked via PRAGMA table_info so EF Core logs zero [ERR] messages!
        (string Table, string Column, string Definition)[] columnMigrations =
        [
            ("Devices",       "NetworkMode",                 "TEXT NOT NULL DEFAULT 'pc-proxy'"),
            ("Devices",       "LastKnownIsp",                "TEXT"),
            ("Devices",       "LastKnownTimezone",           "TEXT"),
            ("Devices",       "ApprovedTemplateId",          "TEXT"),
            ("Devices",       "AutoResetAfterOrderCaptured", "INTEGER NOT NULL DEFAULT 0"),
            ("ProxyProfiles", "AutoRotateMinutes",           "INTEGER NOT NULL DEFAULT 0"),
            ("ProxyProfiles", "LastPublicIp",                "TEXT"),
            ("ProxyProfiles", "LastIsp",                     "TEXT"),
            ("ProxyProfiles", "LastTimezone",                "TEXT"),
            ("ProxyProfiles", "IsHealthy",                   "INTEGER NOT NULL DEFAULT 1"),
            ("ProxyProfiles", "LastRotatedUtc",              "TEXT"),
            ("ShareLinks",               "SecretKeyHash",               "TEXT NOT NULL DEFAULT ''"),
            ("ShopeeOrders",             "T3ReconcileNote",             "TEXT NOT NULL DEFAULT ''"),
            ("ApprovedProfileTemplates", "ForceReinstallApks",          "INTEGER NOT NULL DEFAULT 0")
        ];

        var rawConn = db.Database.GetDbConnection();
        bool openedHere = rawConn.State != System.Data.ConnectionState.Open;
        if (openedHere) rawConn.Open();
        try
        {
            var colsByTable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (table, col, def) in columnMigrations)
            {
                if (!colsByTable.TryGetValue(table, out var existingCols))
                {
                    existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using var checkCmd = rawConn.CreateCommand();
                    checkCmd.CommandText = $"PRAGMA table_info({table});";
                    using var reader = checkCmd.ExecuteReader();
                    while (reader.Read())
                        existingCols.Add(reader.GetString(1));
                    colsByTable[table] = existingCols;
                }

                if (!existingCols.Contains(col))
                {
                    using var alterCmd = rawConn.CreateCommand();
                    alterCmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {def};";
                    alterCmd.ExecuteNonQuery();
                    existingCols.Add(col);
                }
            }
        }
        finally
        {
            if (openedHere) rawConn.Close();
        }

        string[] postColumnStatements =
        [
            "UPDATE Devices SET NetworkMode = 'pc-proxy' WHERE NetworkMode = 'pc-direct';",
            "CREATE INDEX IF NOT EXISTS IX_Devices_AssignedProxyId ON Devices (AssignedProxyId);",
            "CREATE INDEX IF NOT EXISTS IX_Devices_LastKnownIp ON Devices (LastKnownIp);",
            "CREATE INDEX IF NOT EXISTS IX_ProxyProfiles_LocalNicIp ON ProxyProfiles (LocalNicIp);"
        ];
        foreach (string sql in postColumnStatements)
        {
            db.Database.ExecuteSqlRaw(sql);
        }

        var defaultTpl = db.ApprovedProfileTemplates.Find(DeviceSessionResetOrchestrator.DefaultApprovedTemplateId);
        if (defaultTpl is null)
        {
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                          = DeviceSessionResetOrchestrator.DefaultApprovedTemplateId,
                Name                        = "Shopee VN — Làm sạch nhanh (Giữ APK · Khuyên dùng)",
                IsApproved                  = true,
                TargetPackagesCsv           = "com.shopee.vn",
                Locale                      = "vi-VN",
                DefaultTimezone             = "Asia/Ho_Chi_Minh",
                RotateSsaidAndGaid          = true,
                ClearWebViewAndClipboard    = true,
                ForceReinstallApks          = false,
                AutoResetAfterOrderCaptured = false,
                ApprovedBy                  = "System",
                ApprovedUtc                 = DateTimeOffset.UtcNow,
                CreatedUtc                  = DateTimeOffset.UtcNow
            });
        }
        else if (string.Equals(defaultTpl.Name, "Shopee VN Chuẩn (CH Play · Samsung Stock)", StringComparison.Ordinal))
        {
            defaultTpl.Name               = "Shopee VN — Làm sạch nhanh (Giữ APK · Khuyên dùng)";
            defaultTpl.ForceReinstallApks = false;
        }

        var reinstallTpl = db.ApprovedProfileTemplates.Find(DeviceSessionResetOrchestrator.FullReinstallTemplateId);
        if (reinstallTpl is null)
        {
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                          = DeviceSessionResetOrchestrator.FullReinstallTemplateId,
                Name                        = "Shopee VN — Gỡ & Cài mới lại APK (Chuẩn B5)",
                IsApproved                  = true,
                TargetPackagesCsv           = "com.shopee.vn",
                Locale                      = "vi-VN",
                DefaultTimezone             = "Asia/Ho_Chi_Minh",
                RotateSsaidAndGaid          = true,
                ClearWebViewAndClipboard    = true,
                ForceReinstallApks          = true,
                AutoResetAfterOrderCaptured = false,
                ApprovedBy                  = "System",
                ApprovedUtc                 = DateTimeOffset.UtcNow,
                CreatedUtc                  = DateTimeOffset.UtcNow
            });
        }
        else if (!reinstallTpl.IsApproved)
        {
            reinstallTpl.IsApproved  = true;
            reinstallTpl.ApprovedBy  = "System";
            reinstallTpl.ApprovedUtc = DateTimeOffset.UtcNow;
        }
        db.SaveChanges();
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
    if (!isTestHost)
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
