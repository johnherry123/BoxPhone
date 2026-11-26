// ===========================================================================
// BoxPhone.Shared — Device Network Bootstrapper Abstraction
// ===========================================================================
namespace BoxPhone.Shared.Abstractions;

/// <summary>
/// Bootstraps network tunnel on Android device.
/// Two strategies: Root TProxy (production) and VPN APK (test/unrooted fallback).
/// </summary>
public interface IDeviceNetworkBootstrapper
{
    /// <summary>Strategy name for logging/diagnostics.</summary>
    string StrategyName { get; }

    /// <summary>
    /// Ensures the USB cable tunnel is active on the device.
    /// Disables WiFi and mobile data, then establishes the tunnel.
    /// </summary>
    ValueTask<bool> EnsureTunnelAsync(string serial, CancellationToken ct = default);
}
