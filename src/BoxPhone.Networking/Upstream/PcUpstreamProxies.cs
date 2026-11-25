// ===========================================================================
// BoxPhone.Networking.Upstream — PC-to-Phone USB Upstream Providers
//
// Delivers internet from the Windows PC over the USB cable (WiFi=OFF, 4G=OFF):
//   1. DirectPcUpstreamProxy  — Shares PC internet directly over USB.
//   2. ExternalHttpProxy      — Authenticated HTTP/HTTPS proxy + MKVN Reset Link.
//   3. SmartAutoUpstreamProxy — Auto-detects SOCKS5 vs HTTP proxy protocol so
//                               users can paste ip:port:user:pass without worrying
//                               whether their provider issued HTTP or SOCKS5.
// ===========================================================================
using System.Net.Http.Headers;

namespace BoxPhone.Networking.Upstream;

/// <summary>
/// Routes phone traffic directly through the Windows PC's internet connection over USB.
/// No WiFi or 4G SIM is used on the phone.
/// </summary>
public sealed class DirectPcUpstreamProxy : IUpstreamProxy
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(12) };

    public ProxyType Type          => ProxyType.DirectPc;
    public string    LocalBindIp   => "0.0.0.0";
    public int       LocalBindPort => 0;

    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay  = true,
            DualMode = true
        };

        try
        {
            if (IPAddress.TryParse(targetHost, out var ip))
                await socket.ConnectAsync(new IPEndPoint(ip, targetPort), ct);
            else
                await socket.ConnectAsync(targetHost, targetPort, ct);

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        var meta = await IpMetadataProbe.QueryDirectAsync(SharedHttp, ct);
        return new IpRotationResult(
            Success:               !string.IsNullOrEmpty(meta.Ip),
            NewIp:                 meta.Ip,
            OldIp:                 string.Empty,
            Asn:                   meta.Asn,
            Isp:                   meta.Isp,
            IsMobileOrResidential: true,
            LatencyMs:             meta.LatencyMs,
            TimezoneId:            meta.Timezone,
            FailureReason:         string.IsNullOrEmpty(meta.Ip) ? "PC has no internet connection" : null);
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        var meta = await IpMetadataProbe.QueryDirectAsync(SharedHttp, ct);
        return meta.Ip;
    }
}

/// <summary>
/// Routes phone traffic through an external HTTP/HTTPS proxy (with optional Basic Auth)
/// and supports active IP rotation via HTTP Reset Link (e.g. Proxy MKVN).
/// </summary>
public sealed class ExternalHttpProxy : IUpstreamProxy, IAsyncDisposable
{
    private readonly ILogger            _log;
    private readonly ExternalSocks5Options _opts;
    private readonly HttpClient         _rotationHttp = new() { Timeout = TimeSpan.FromSeconds(25) };
    private string _currentIp = string.Empty;

    public ProxyType Type          => ProxyType.ExternalHttp;
    public string    LocalBindIp   => string.Empty;
    public int       LocalBindPort => 0;

    public ExternalHttpProxy(ILogger log, ExternalSocks5Options opts)
    {
        _log  = log;
        _opts = opts;
    }

    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay  = true,
            DualMode = true
        };

        try
        {
            if (IPAddress.TryParse(_opts.Host, out var ip))
                await socket.ConnectAsync(new IPEndPoint(ip, _opts.Port), ct);
            else
                await socket.ConnectAsync(_opts.Host, _opts.Port, ct);

            await HttpConnectHandshakeAsync(socket, targetHost, targetPort, _opts.Username, _opts.Password, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        string oldIp = _currentIp;

        if (!string.IsNullOrWhiteSpace(_opts.ResetLinkUrl))
        {
            _log.LogInformation("[ExtHttp] Calling proxy reset link: {Url}", _opts.ResetLinkUrl);
            try
            {
                using var resp = await _rotationHttp.GetAsync(_opts.ResetLinkUrl, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "[ExtHttp] Reset link warning (continuing to IP check).");
            }

            // Smart fast poll (2s intervals up to 12s) so 3s rotating proxies finish fast
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(2_000, ct);
                try
                {
                    string candidate = await GetCurrentPublicIpAsync(ct);
                    if (!string.IsNullOrEmpty(candidate) &&
                        (string.IsNullOrEmpty(oldIp) || !string.Equals(candidate, oldIp, StringComparison.Ordinal)))
                    {
                        _currentIp = candidate;
                        return new IpRotationResult(true, candidate, oldIp, string.Empty, string.Empty, true, 0, string.Empty);
                    }
                }
                catch when (!ct.IsCancellationRequested) { }
            }
        }

        string current = await GetCurrentPublicIpAsync(ct);
        _currentIp = current;
        bool ok = !string.IsNullOrEmpty(current);
        return new IpRotationResult(
            ok, current, oldIp, string.Empty, string.Empty, true, 0, string.Empty,
            ok ? null : "Cannot reach internet via HTTP proxy");
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        using var socket = await ConnectUpstreamAsync("api.ipify.org", 80, ct);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        byte[] req = Encoding.ASCII.GetBytes(
            "GET /?format=text HTTP/1.1\r\nHost: api.ipify.org\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req, ct);
        await stream.FlushAsync(ct);

        string body = await IpMetadataProbe.ReadHttpBodyFastAsync(stream, ct);
        string[] lines = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            if (IPAddress.TryParse(line, out _))
                return line;
        }
        return string.Empty;
    }

    internal static async ValueTask HttpConnectHandshakeAsync(
        Socket socket, string targetHost, int targetPort,
        string? username, string? password, CancellationToken ct)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var sb = new StringBuilder(256);
        sb.Append("CONNECT ").Append(targetHost).Append(':').Append(targetPort).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(targetHost).Append(':').Append(targetPort).Append("\r\n");
        if (!string.IsNullOrEmpty(username))
        {
            string rawAuth = $"{username}:{password ?? string.Empty}";
            string b64Auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawAuth));
            sb.Append("Proxy-Authorization: Basic ").Append(b64Auth).Append("\r\n");
        }
        sb.Append("Proxy-Connection: Keep-Alive\r\n\r\n");

        byte[] reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(reqBytes, ct);
        await stream.FlushAsync(ct);

        // Read byte-by-byte up to \r\n\r\n so we NEVER over-read tunnelled TLS payload bytes!
        byte[] hdrBuf = new byte[4096];
        int    len    = 0;
        byte[] one    = new byte[1];
        while (len < hdrBuf.Length)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n == 0)
                throw new EndOfStreamException("HTTP proxy closed connection during CONNECT handshake.");
            hdrBuf[len++] = one[0];
            if (len >= 4 &&
                hdrBuf[len - 4] == '\r' && hdrBuf[len - 3] == '\n' &&
                hdrBuf[len - 2] == '\r' && hdrBuf[len - 1] == '\n')
            {
                break;
            }
        }

        string statusLine = Encoding.ASCII.GetString(hdrBuf, 0, Math.Min(len, 64));
        if (!statusLine.Contains(" 200", StringComparison.Ordinal))
        {
            string firstLine = statusLine.Split('\r', '\n')[0];
            throw new SocketException((int)SocketError.ConnectionRefused,
                $"HTTP proxy CONNECT rejected: {firstLine}");
        }
    }

    public ValueTask DisposeAsync()
    {
        _rotationHttp.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Auto-detecting upstream wrapper: tries SOCKS5 first (or HTTP if configured as ExternalHttp),
/// and automatically falls back to the other protocol if the proxy server speaks HTTP vs SOCKS5.
/// </summary>
public sealed class SmartAutoUpstreamProxy : IUpstreamProxy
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

        // First connection: probe SOCKS5, fallback to HTTP CONNECT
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
}

/// <summary>
/// Queries public IP, ISP, ASN, and Timezone through an arbitrary <see cref="IUpstreamProxy"/>
/// so the phone's timezone &amp; locale can be automatically synced to match its proxy IP.
/// </summary>
public static class IpMetadataProbe
{
    public sealed record IpMeta(string Ip, string Isp, string Asn, string Timezone, string CountryCode, int LatencyMs);

    public static async ValueTask<IpMeta> QueryViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var ipApiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ipApiCts.CancelAfter(4_500);

            using var socket = await proxy.ConnectUpstreamAsync("ip-api.com", 80, ipApiCts.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);

            byte[] req = Encoding.ASCII.GetBytes(
                "GET /json/?fields=status,countryCode,timezone,isp,as,query HTTP/1.1\r\n" +
                "Host: ip-api.com\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(req, ipApiCts.Token);
            await stream.FlushAsync(ipApiCts.Token);

            string body = await ReadHttpBodyFastAsync(stream, ipApiCts.Token);
            sw.Stop();

            int idx  = body.IndexOf('{');
            string j = idx >= 0 ? body[idx..] : string.Empty;
            var meta = ParseIpApiJson(j, (int)sw.ElapsedMilliseconds);
            if (!string.IsNullOrEmpty(meta.Ip))
                return meta;
        }
        catch when (!ct.IsCancellationRequested) { }

        // Fallback if ip-api.com rate-limits (HTTP 429) or port 80 stalls: query api.ipify.org via proxy
        sw.Restart();
        string fallbackIp = await proxy.GetCurrentPublicIpAsync(ct);
        sw.Stop();
        return new IpMeta(fallbackIp, "Proxy Verified", string.Empty, "Asia/Ho_Chi_Minh", "VN", (int)sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Reads an HTTP/1.1 response body without waiting for TCP FIN when an upstream HTTP proxy
    /// keeps Proxy-Connection alive despite Connection: close.
    /// </summary>
    internal static async ValueTask<string> ReadHttpBodyFastAsync(Stream stream, CancellationToken ct)
    {
        byte[] buf = new byte[8192];
        int total = 0;
        int headerEnd = -1;
        int contentLength = -1;

        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
            if (n == 0) break;
            total += n;

            if (headerEnd < 0)
            {
                for (int i = 0; i <= total - 4; i++)
                {
                    if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                    {
                        headerEnd = i + 4;
                        string hdrs = Encoding.ASCII.GetString(buf, 0, i);
                        foreach (string line in hdrs.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                int.TryParse(line["Content-Length:".Length..].Trim(), out int cl))
                            {
                                contentLength = cl;
                            }
                        }
                        break;
                    }
                }
            }

            if (headerEnd >= 0)
            {
                int bodyBytes = total - headerEnd;
                if (contentLength >= 0 && bodyBytes >= contentLength)
                    break;

                // If chunked/no content-length, stop as soon as JSON object closes or IP line finishes
                if (contentLength < 0 && bodyBytes > 0)
                {
                    string partial = Encoding.UTF8.GetString(buf, headerEnd, bodyBytes);
                    if (partial.Contains('}') || partial.EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal))
                        break;
                }
            }
        }

        if (headerEnd < 0 || headerEnd >= total)
            return string.Empty;

        int take = contentLength >= 0 ? Math.Min(contentLength, total - headerEnd) : (total - headerEnd);
        return Encoding.UTF8.GetString(buf, headerEnd, take).Trim();
    }

    public static async ValueTask<IpMeta> QueryDirectAsync(HttpClient http, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string j = await http.GetStringAsync(
            "http://ip-api.com/json/?fields=status,countryCode,timezone,isp,as,query", ct);
        sw.Stop();
        return ParseIpApiJson(j, (int)sw.ElapsedMilliseconds);
    }

    private static IpMeta ParseIpApiJson(string json, int latencyMs)
    {
        string cc = Extract(json, "countryCode");
        string tz = Extract(json, "timezone");
        if (string.Equals(cc, "VN", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(tz) || string.Equals(tz, "Asia/Bangkok", StringComparison.OrdinalIgnoreCase)))
        {
            tz = "Asia/Ho_Chi_Minh";
        }

        return new IpMeta(
            Ip:          Extract(json, "query"),
            Isp:         Extract(json, "isp"),
            Asn:         Extract(json, "as"),
            Timezone:    tz,
            CountryCode: cc,
            LatencyMs:   latencyMs);
    }

    private static string Extract(string json, string field)
    {
        string key = $"\"{field}\":\"";
        int s = json.IndexOf(key, StringComparison.Ordinal);
        if (s < 0) return string.Empty;
        s += key.Length;
        int e = json.IndexOf('"', s);
        return e > s ? json[s..e] : string.Empty;
    }
}

