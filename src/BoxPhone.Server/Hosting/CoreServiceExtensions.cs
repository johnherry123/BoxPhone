// ===========================================================================
// BoxPhone.Server - Core / device / network / order service registration
// ===========================================================================
using BoxPhone.Server.Services;
using BoxPhone.Runtime.Workflow;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.IpVerification;

namespace BoxPhone.Server.Hosting;

public static class CoreServiceExtensions
{
    public static WebApplicationBuilder AddBoxPhoneServices(this WebApplicationBuilder builder, bool isTestHost)
    {
        builder.Services.AddSingleton<DeviceActorSupervisor>();
        builder.Services.AddSingleton<HumanizerEngine>();

        // Networking layer (register both concrete HardKillSwitch and IKillSwitch interface)
        builder.Services.AddSingleton<HardKillSwitch>();
        builder.Services.AddSingleton<IKillSwitch>(sp => sp.GetRequiredService<HardKillSwitch>());
        builder.Services.AddSingleton<IpAuditorService>();
        builder.Services.AddSingleton<IIpAuditor>(sp => sp.GetRequiredService<IpAuditorService>());
        builder.Services.AddSingleton<PcUsbNetworkCoordinator>();
        builder.Services.AddSingleton<ITelemetryPublisher, SignalRTelemetryPublisher>();
        builder.Services.AddSingleton<ShopeeAuthSessionManager>();
        builder.Services.AddSingleton<DeviceControlLeaseManager>();
        builder.Services.AddSingleton<RemoteControlAuditTracker>();

        string yoloModelPath = builder.Configuration["BoxPhone:YoloModelPath"] ?? "models/yolov8n_ui.onnx";
        builder.Services.AddSingleton<IVisionEngine>(sp => new YoloOnnxVisionEngine(
            sp.GetRequiredService<ILogger<YoloOnnxVisionEngine>>(),
            yoloModelPath));

        // Use real USB ADB + scrcpy hardware factories in live server runs;
        // keep Null factories when running under xUnit WebApplicationFactory tests.
        bool hardwareEnabled = builder.Configuration.GetValue<bool>("BoxPhone:HardwareEnabled", !isTestHost);

        if (hardwareEnabled)
        {
            // Registered first so it stops last: gives Wi-Fi/mobile data back to every phone on shutdown.
        builder.Services.AddSingleton<RadioRestoreService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RadioRestoreService>());
        builder.Services.AddSingleton<IUpstreamProxyFactory,  DatabaseUpstreamProxyFactory>();
            builder.Services.AddSingleton<IDeviceTransportFactory, RealDeviceTransportFactory>();
            builder.Services.AddHostedService<ProxyAutoRotationService>();
            builder.Services.AddHostedService<ReverseTunnelWatchdog>();
            builder.Services.AddHostedService<DeviceClockSyncService>();
            builder.Services.AddHostedService<VisionMonitoringService>();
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
        builder.Services.AddSingleton<SystemReadinessEvaluator>();

        // Shopee Order Capture, Carrier Tracking, T3 Reconciliation & 6-Step Session Reset
        builder.Services.AddSingleton<CarrierTrackingClient>();
        builder.Services.AddSingleton<OrderExcelAndT3Service>();
        builder.Services.AddSingleton<OrderExportAndT3Service>();
        builder.Services.AddSingleton<DeviceSessionResetOrchestrator>();
        builder.Services.AddSingleton<OrderCaptureCoordinator>(sp => new OrderCaptureCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<DeviceActorSupervisor>(),
            sp.GetRequiredService<ILogger<OrderCaptureCoordinator>>(),
            sp.GetService<ITelemetryPublisher>(),
            Path.Combine(builder.Environment.ContentRootPath, "data"),
            sp.GetService<ShopeeAuthSessionManager>(),
            sp.GetService<PublicShareTunnelService>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderCaptureCoordinator>());
        builder.Services.AddSingleton<OrderTrackingBackgroundService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderTrackingBackgroundService>());

        string[]? configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
        builder.Services.AddCors(opt => opt.AddDefaultPolicy(p =>
        {
            if (configuredOrigins is { Length: > 0 })
            {
                p.WithOrigins(configuredOrigins).AllowAnyHeader().AllowAnyMethod();
            }
            else
            {
                p.SetIsOriginAllowed(origin =>
                {
                    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
                    return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                        || (System.Net.IPAddress.TryParse(uri.Host, out var ip) && System.Net.IPAddress.IsLoopback(ip));
                }).AllowAnyHeader().AllowAnyMethod();
            }
        }));
        builder.Services.AddHealthChecks();

        return builder;
    }
}
