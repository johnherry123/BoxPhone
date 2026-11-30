namespace BoxPhone.Server.Hosting;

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
