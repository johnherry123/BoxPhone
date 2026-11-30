namespace BoxPhone.Server.Hosting;

/// <summary>Returns a no-op upstream proxy — real proxy is loaded from DB profile.</summary>
internal sealed class NullUpstreamProxyFactory : IUpstreamProxyFactory
{
    public IUpstreamProxy Create(string deviceSerial)
        => new NullUpstreamProxy();
}
