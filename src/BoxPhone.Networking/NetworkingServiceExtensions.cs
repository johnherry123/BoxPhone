// ===========================================================================
// BoxPhone.Networking — Dependency Injection Extensions
//
// Đăng ký tất cả singleton services của Layer 2 vào IServiceCollection.
// Sử dụng trong Program.cs hoặc Startup:
//   builder.Services.AddBoxPhoneNetworking();
// ===========================================================================
using BoxPhone.Networking.IpVerification;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;
using Microsoft.Extensions.DependencyInjection;

namespace BoxPhone.Networking;

public static class NetworkingServiceExtensions
{
    /// <summary>
    /// Đăng ký toàn bộ Networking Layer services:
    ///   • <see cref="HardKillSwitch"/> — singleton; cũng bind vào <see cref="IKillSwitch"/>.
    ///   • <see cref="IpAuditorService"/> — singleton orchestrator xác thực IP.
    /// </summary>
    public static IServiceCollection AddBoxPhoneNetworking(this IServiceCollection services)
    {
        // HardKillSwitch là singleton duy nhất, được bind vào cả concrete + interface
        services.AddSingleton<HardKillSwitch>();
        services.AddSingleton<IKillSwitch>(sp => sp.GetRequiredService<HardKillSwitch>());

        // IpAuditorService — stateless retry orchestrator
        services.AddSingleton<IpAuditorService>();

        return services;
    }

    /// <summary>
    /// Đăng ký thêm <see cref="ExternalSocks5Proxy"/> với cấu hình tường minh.
    /// </summary>
    public static IServiceCollection AddExternalSocks5Proxy(
        this IServiceCollection   services,
        ExternalSocks5Options     opts)
    {
        services.AddSingleton(opts);
        services.AddSingleton<ExternalSocks5Proxy>();
        services.AddSingleton<IUpstreamProxy>(sp => sp.GetRequiredService<ExternalSocks5Proxy>());
        return services;
    }

    /// <summary>
    /// Đăng ký thêm <see cref="DcomHiLinkProxy"/> với cấu hình tường minh.
    /// </summary>
    public static IServiceCollection AddDcomHiLinkProxy(
        this IServiceCollection services,
        DcomHiLinkOptions       opts)
    {
        services.AddSingleton(opts);
        services.AddSingleton<DcomHiLinkProxy>();
        services.AddSingleton<IUpstreamProxy>(sp => sp.GetRequiredService<DcomHiLinkProxy>());
        return services;
    }
}
