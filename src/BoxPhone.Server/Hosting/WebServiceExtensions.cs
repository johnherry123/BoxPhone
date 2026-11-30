// ===========================================================================
// BoxPhone.Server - Web / SignalR / JSON / EF registration
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using BoxPhone.Server.Persistence;

namespace BoxPhone.Server.Hosting;

public static class WebServiceExtensions
{
    public static WebApplicationBuilder AddBoxPhoneWeb(this WebApplicationBuilder builder)
    {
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

        return builder;
    }
}
