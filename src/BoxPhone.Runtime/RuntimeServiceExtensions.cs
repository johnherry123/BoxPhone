// ===========================================================================
// BoxPhone.Runtime — DI Registration Extensions
// ===========================================================================
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Runtime.Vision;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BoxPhone.Runtime;

/// <summary>
/// Extension methods to register all BoxPhone.Runtime services into the DI container.
/// </summary>
public static class RuntimeServiceExtensions
{
    /// <summary>
    /// Đăng ký toàn bộ dịch vụ Runtime: Vision, Humanizer, Fleet, Actors.
    /// </summary>
    /// <param name="services">IServiceCollection cần đăng ký vào.</param>
    /// <param name="modelPath">Đường dẫn đến file ONNX YOLOv8 (mặc định: models/yolov8n_ui.onnx).</param>
    public static IServiceCollection AddBoxPhoneRuntime(
        this IServiceCollection services,
        string modelPath = "models/yolov8n_ui.onnx")
    {
        // ── Vision ────────────────────────────────────────────────────────────
        services.AddSingleton<YoloOnnxVisionEngine>(sp =>
            new YoloOnnxVisionEngine(
                sp.GetRequiredService<ILogger<YoloOnnxVisionEngine>>(),
                modelPath));

        services.AddSingleton<IVisionEngine>(sp =>
            sp.GetRequiredService<YoloOnnxVisionEngine>());

        // ── Humanizer ─────────────────────────────────────────────────────────
        services.AddSingleton<HumanizerEngine>();
        services.AddSingleton<IHumanizerEngine>(sp =>
            sp.GetRequiredService<HumanizerEngine>());

        // ── Actors ────────────────────────────────────────────────────────────
        services.AddSingleton<DeviceActorSupervisor>();

        // DeviceFleetManager is an IHostedService — auto-started by the host.
        services.AddHostedService<DeviceFleetManager>();

        return services;
    }
}

