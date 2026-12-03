namespace BoxPhone.Networking.Upstream;

/// <summary>
/// Routes phone traffic through an external HTTP/HTTPS proxy (with optional Basic Auth)
/// and supports active IP rotation via HTTP Reset Link using a shared static <see cref="SocketsHttpHandler"/>.
/// </summary>
public sealed class ExternalHttpProxy : IUpstreamProxy, IAsyncDisposable
{
    private static readonly SocketsHttpHandler SharedRotationHandler = new()
    {
        UseProxy                 = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 64
    };
    private static readonly HttpClient SharedRotationHttp = new(SharedRotationHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly ILogger               _log;
    private readonly ExternalSocks5Options _opts;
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
        Socket socket = IPAddress.TryParse(_opts.Host, out var ip)
            ? new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay           = true,
                ReceiveBufferSize = 262_144,
                SendBufferSize    = 262_144
            }
            : new Socket(SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay           = true,
                DualMode          = true,
                ReceiveBufferSize = 262_144,
                SendBufferSize    = 262_144
            };

        try
        {
            if (ip is not null)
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
            if (!SecurityValidation.ValidateOutboundHttpUrl(_opts.ResetLinkUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? urlError))
            {
                _log.LogWarning("[ExtHttp] Rejected unsafe reset link: {Err}", urlError);
                return new IpRotationResult(false, oldIp, oldIp, string.Empty, string.Empty, false, 0, string.Empty,
                    $"Unsafe reset link URL: {urlError}");
            }

            _log.LogInformation("[ExtHttp] Calling proxy reset link: {Url}", SecurityValidation.RedactUrlSecrets(_opts.ResetLinkUrl));
            try
            {
                using var resp = await SharedRotationHttp.GetAsync(_opts.ResetLinkUrl, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    int statusCode = (int)resp.StatusCode;
                    string errBody = (await resp.Content.ReadAsStringAsync(ct)).Trim();
                    string safeNote = errBody.Length > 180 ? errBody[..180] : errBody;
                    _log.LogWarning("[ExtHttp] Reset link returned HTTP {Code}: {Body}", statusCode, safeNote);

                    if (statusCode is 401 or 403 or 407 or 429)
                    {
                        return new IpRotationResult(
                            false, oldIp, oldIp, string.Empty, string.Empty, false, 0, string.Empty,
                            $"Proxy reset API rejected request (HTTP {statusCode}).");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "[ExtHttp] Reset link request failed.");
                return new IpRotationResult(
                    false, oldIp, oldIp, string.Empty, string.Empty, false, 0, string.Empty,
                    $"Reset link error: {ex.Message}");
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

        (int statusCode, string body) = await IpMetadataProbe.ReadHttpResponseFastAsync(stream, ct);
        if (statusCode is >= 200 and < 300)
        {
            string[] lines = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string line in lines)
            {
                if (IPAddress.TryParse(line, out _))
                    return line;
            }
        }
        return string.Empty;
    }

    internal static async ValueTask HttpConnectHandshakeAsync(
        Socket socket, string targetHost, int targetPort,
        string? username, string? password, CancellationToken ct)
    {
        if (targetHost.AsSpan().IndexOfAny('\r', '\n', ' ') >= 0)
            throw new ArgumentException("Invalid HTTP CONNECT target host.", nameof(targetHost));

        if (!string.IsNullOrEmpty(username) &&
            (username.AsSpan().IndexOfAny('\r', '\n') >= 0 ||
             (password is not null && password.AsSpan().IndexOfAny('\r', '\n') >= 0)))
        {
            throw new ArgumentException("HTTP proxy credentials cannot contain CR/LF characters.");
        }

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
        byte[] hdrBuf = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int    len = 0;
            byte[] one = new byte[1];
            bool foundEnd = false;
            while (len < 4096)
            {
                int n = await stream.ReadAsync(one, ct);
                if (n == 0)
                    throw new EndOfStreamException("HTTP proxy closed connection during CONNECT handshake.");
                hdrBuf[len++] = one[0];
                if (len >= 4 &&
                    hdrBuf[len - 4] == '\r' && hdrBuf[len - 3] == '\n' &&
                    hdrBuf[len - 2] == '\r' && hdrBuf[len - 1] == '\n')
                {
                    foundEnd = true;
                    break;
                }
            }

            if (!foundEnd)
                throw new InvalidDataException("HTTP proxy CONNECT response header exceeded 4096 bytes.");

            string headerText = Encoding.ASCII.GetString(hdrBuf, 0, len);
            int firstBreak = headerText.IndexOf("\r\n", StringComparison.Ordinal);
            string firstLine = firstBreak > 0 ? headerText[..firstBreak] : headerText.Trim();
            string[] statusParts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool ok200 = statusParts.Length >= 2
                && statusParts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase)
                && string.Equals(statusParts[1], "200", StringComparison.Ordinal);
            if (!ok200)
            {
                throw new SocketException((int)SocketError.ConnectionRefused,
                    $"HTTP proxy CONNECT rejected: {firstLine}");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(hdrBuf);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
