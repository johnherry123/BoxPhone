namespace BoxPhone.Networking.Upstream;

/// <summary>
/// Auto-detecting upstream wrapper: tries SOCKS5 first (or HTTP if configured as ExternalHttp),
/// and automatically falls back to the other protocol if the proxy server speaks HTTP vs SOCKS5.
/// NEVER falls back to <see cref="DirectPcUpstreamProxy"/>.
/// </summary>
public sealed class SmartAutoUpstreamProxy : IUpstreamProxy, IAsyncDisposable
{
    private readonly ExternalSocks5Proxy _socks5;
    private readonly ExternalHttpProxy   _http;
    private volatile int _preferred; // 0 = unknown, 1 = socks5, 2 = http

    public SmartAutoUpstreamProxy(ILoggerFactory loggerFactory, ExternalSocks5Options opts, bool preferHttp = false)
    {
        _socks5    = new ExternalSocks5Proxy(loggerFactory.CreateLogger<ExternalSocks5Proxy>(), opts);
        _http      = new ExternalHttpProxy(loggerFactory.CreateLogger<ExternalHttpProxy>(), opts);
        _preferred = preferHttp ? 2 : 0;
    }

    public ProxyType Type          => _preferred == 2 ? ProxyType.ExternalHttp : ProxyType.ExternalSocks5;
    public string    LocalBindIp   => string.Empty;
    public int       LocalBindPort => 0;

    public async ValueTask<Socket> ConnectUpstreamAsync(string targetHost, int targetPort, CancellationToken ct)
    {
        if (_preferred == 1) return await _socks5.ConnectUpstreamAsync(targetHost, targetPort, ct);
        if (_preferred == 2) return await _http.ConnectUpstreamAsync(targetHost, targetPort, ct);

        try
        {
            var s = await _socks5.ConnectUpstreamAsync(targetHost, targetPort, ct);
            _preferred = 1;
            return s;
        }
        catch when (!ct.IsCancellationRequested)
        {
            var s = await _http.ConnectUpstreamAsync(targetHost, targetPort, ct);
            _preferred = 2;
            return s;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        if (_preferred == 0)
        {
            try { _ = await GetCurrentPublicIpAsync(ct); }
            catch when (!ct.IsCancellationRequested) { }
        }

        if (_preferred == 1) return await _socks5.RotateIpAsync(ct);
        if (_preferred == 2) return await _http.RotateIpAsync(ct);

        try
        {
            var res = await _socks5.RotateIpAsync(ct);
            if (res.Success) { _preferred = 1; return res; }
        }
        catch when (!ct.IsCancellationRequested) { }

        var httpRes = await _http.RotateIpAsync(ct);
        if (httpRes.Success) _preferred = 2;
        return httpRes;
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        if (_preferred == 1) return await _socks5.GetCurrentPublicIpAsync(ct);
        if (_preferred == 2) return await _http.GetCurrentPublicIpAsync(ct);
        try
        {
            string ip = await _socks5.GetCurrentPublicIpAsync(ct);
            if (!string.IsNullOrEmpty(ip)) { _preferred = 1; return ip; }
        }
        catch when (!ct.IsCancellationRequested) { }

        string httpIp = await _http.GetCurrentPublicIpAsync(ct);
        if (!string.IsNullOrEmpty(httpIp)) _preferred = 2;
        return httpIp;
    }

    public async ValueTask DisposeAsync()
    {
        await _socks5.DisposeAsync();
        await _http.DisposeAsync();
    }
}
