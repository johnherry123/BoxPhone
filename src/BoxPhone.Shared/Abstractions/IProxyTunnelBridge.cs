namespace BoxPhone.Shared.Abstractions;

/// <summary>SOCKS5 bridge nội bộ cho 1 thiết bị.</summary>
public interface IProxyTunnelBridge : IAsyncDisposable
{
    string DeviceSerial { get; }
    int    ListenPort   { get; }
    ValueTask StartAsync(CancellationToken ct = default);
    ValueTask StopAsync(CancellationToken ct = default);
}
