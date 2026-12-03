// ===========================================================================
// BoxPhone.Server - Program.cs (thin host)
// ===========================================================================
using Serilog;
using BoxPhone.Server.Hosting;
using BoxPhone.Infrastructure.Persistence;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.File(
        "logs/boxphone-.log",
        rollingInterval: RollingInterval.Day,
        fileSizeLimitBytes: 50_000_000,
        rollOnFileSizeLimit: true,
        retainedFileCountLimit: 30,
        shared: true)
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
        .WriteTo.File(
            "logs/boxphone-.log",
            rollingInterval: RollingInterval.Day,
            fileSizeLimitBytes: 50_000_000,
            rollOnFileSizeLimit: true,
            retainedFileCountLimit: 30,
            shared: true),
        preserveStaticLogger: true);

    builder
        .AddBoxPhoneWeb()
        .AddBoxPhoneAuth(isTestHost)
        .AddBoxPhoneServices(isTestHost);

    var app = builder.Build();

    app.UseBoxPhonePipeline();
    app.MapBoxPhoneEndpoints();

    // Ensure DB + WAL on startup, plus non-destructive column migrations for existing boxphone.db
    DatabaseInitializer.Initialize(
        app.Services,
        DeviceSessionResetOrchestrator.DefaultApprovedTemplateId,
        DeviceSessionResetOrchestrator.FullReinstallTemplateId);

    Log.Information("BoxPhone Server starting — Phase 5 Production.");
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "BoxPhone Server startup failed.");
    Environment.ExitCode = 1;
}
finally
{
    if (!isTestHost)
        Log.CloseAndFlush();
}

// Required for WebApplicationFactory<Program> in integration tests
public partial class Program { }
