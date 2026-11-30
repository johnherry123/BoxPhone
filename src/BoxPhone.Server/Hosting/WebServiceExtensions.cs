// ===========================================================================
// BoxPhone.Server - Web / SignalR / JSON / EF registration
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure;
using BoxPhone.Infrastructure.Persistence;

namespace BoxPhone.Server.Hosting;

public static class WebServiceExtensions
{
    public static WebApplicationBuilder AddBoxPhoneWeb(this WebApplicationBuilder builder)
    {
        builder.Services.AddBoxPhonePersistence(builder.Configuration);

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
