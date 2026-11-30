using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>Nguồn proxy thượng nguồn (External SOCKS5 hoặc USB Dcom HiLink).</summary>
public interface IUpstreamProxy
{
    ProxyType Type          { get; }
    string    LocalBindIp   { get; }
    int       LocalBindPort { get; }

    bool IsPinned => false;
    IDisposable PinForCriticalWorkflow() => NullPinLease.Instance;

    ValueTask<Socket> ConnectUpstreamAsync(string targetHost, int targetPort, CancellationToken ct);
    ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default);
    ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default);
}
