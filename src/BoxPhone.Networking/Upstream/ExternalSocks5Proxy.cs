// ===========================================================================
// BoxPhone.Networking.Upstream — External SOCKS5 Proxy (Thuê ngoài)
//
// Hỗ trợ:
//   • SOCKS5 upstream kèm RFC 1929 Username/Password auth.
//   • Rotation API (HTTP GET) với retry loop + xác nhận IP đã thay đổi.
//   • GetCurrentPublicIpAsync đi xuyên qua chính proxy (không rò rỉ IP thật).
//   • Lấy thông tin metadata IP qua ip-api.com thay vì api4.my-ip.io.
// ===========================================================================
using System.Text.Json;

namespace BoxPhone.Networking.Upstream;

public sealed class ExternalSocks5Proxy : IUpstreamProxy, IAsyncDisposable
{
    private readonly ILogger<ExternalSocks5Proxy> _log;
    private readonly ExternalSocks5Options        _opts;

    // Shared static SocketsHttpHandler cho Rotation API (tránh cấp phát lại HttpClient mỗi chu kỳ)
    private static readonly SocketsHttpHandler SharedRotationHandler = new()
    {
        UseProxy                 = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 64
    };
    private static readonly HttpClient SharedRotationHttp = new(SharedRotationHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public ProxyType Type          => ProxyType.ExternalSocks5;
    public string    LocalBindIp   => string.Empty; // Không bind NIC cụ thể — dùng default route
    public int       LocalBindPort => 0;

    private string _currentIp = string.Empty;
    private IPAddress? _cachedProxyHostIp;
    private long _cachedProxyHostTicks;

    public ExternalSocks5Proxy(ILogger<ExternalSocks5Proxy> log, ExternalSocks5Options opts)
    {
        _log  = log;
        _opts = opts;
    }

    // -------------------------------------------------------------------------
    // IUpstreamProxy — ConnectUpstreamAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Mở một kết nối TCP qua upstream SOCKS5 proxy tới (targetHost, targetPort).
    /// Tên miền KHÔNG được resolve cục bộ — đẩy ATYP=0x03 verbatim.
    /// </summary>
    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        IPAddress? proxyIp = await ResolveProxyHostCachedAsync(ct);
        var socket = proxyIp is not null
            ? new Socket(proxyIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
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
            if (proxyIp is not null)
                await socket.ConnectAsync(new IPEndPoint(proxyIp, _opts.Port), ct);
            else
                await socket.ConnectAsync(_opts.Host, _opts.Port, ct);

            await Socks5UpstreamHandshake.ConnectAsync(
                socket, targetHost, targetPort,
                _opts.Username, _opts.Password, ct);

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async ValueTask<IPAddress?> ResolveProxyHostCachedAsync(CancellationToken ct)
    {
        if (IPAddress.TryParse(_opts.Host, out var literalIp))
            return literalIp;

        long now = Environment.TickCount64;
        if (_cachedProxyHostIp is { } cached && (now - Interlocked.Read(ref _cachedProxyHostTicks)) < 60_000)
            return cached;

        try
        {
            IPAddress[] addrs = await Dns.GetHostAddressesAsync(_opts.Host, ct);
            IPAddress? chosen = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                             ?? addrs.FirstOrDefault();
            if (chosen is not null)
            {
                _cachedProxyHostIp = chosen;
                Interlocked.Exchange(ref _cachedProxyHostTicks, now);
                return chosen;
            }
        }
        catch { }
        return _cachedProxyHostIp;
    }

    // -------------------------------------------------------------------------
    // IUpstreamProxy — RotateIpAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Xoay IP qua Rotation API URL với retry loop:
    ///   1. GET ResetLinkUrl.
    ///   2. Chờ RotationWaitMs.
    ///   3. Kiểm tra IP mới khác IP cũ.
    ///   4. Nếu giống, retry tối đa MaxRotationRetries lần.
    /// IpAuditorService sẽ được gọi bên ngoài bởi orchestrator — phương thức này
    /// chỉ đảm bảo IP đã thực sự thay đổi trước khi trả kết quả.
    /// </summary>
    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_currentIp))
        {
            try { _currentIp = await GetCurrentPublicIpAsync(ct); }
            catch when (!ct.IsCancellationRequested) { }
        }

        string oldIp = _currentIp;
        if (string.IsNullOrWhiteSpace(_opts.ResetLinkUrl))
        {
            string staticIp = await GetCurrentPublicIpAsync(ct);
            _currentIp = staticIp;
            bool ok = !string.IsNullOrEmpty(staticIp);
            return new IpRotationResult(
                ok, staticIp, oldIp, string.Empty, string.Empty, true, 0, string.Empty,
                ok ? null : "Cannot reach upstream SOCKS5 proxy");
        }
        if (!SecurityValidation.ValidateOutboundHttpUrl(_opts.ResetLinkUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? urlError))
        {
            _log.LogWarning("[ExtSocks5] Rejected unsafe reset link: {Err}", urlError);
            return new IpRotationResult(
                false, _currentIp, oldIp, string.Empty, string.Empty, false, 0, string.Empty,
                $"Unsafe reset link URL: {urlError}");
        }

        string safeResetUrl = SecurityValidation.RedactUrlSecrets(_opts.ResetLinkUrl);
        _log.LogInformation("[ExtSocks5] Rotating IP via reset link: {Url}", safeResetUrl);

        string lastProviderNote = string.Empty;

        for (int attempt = 1; attempt <= _opts.MaxRotationRetries; attempt++)
        {
            try
            {
                // ── 1. Gọi link reset ─────────────────────────────────────────
                using HttpResponseMessage resp = await SharedRotationHttp.GetAsync(
                    _opts.ResetLinkUrl, ct);
                string resetBody = (await resp.Content.ReadAsStringAsync(ct)).Trim();
                if (!string.IsNullOrWhiteSpace(resetBody))
                    lastProviderNote = resetBody.Length > 200 ? resetBody[..200] : resetBody;

                if (!resp.IsSuccessStatusCode)
                {
                    int statusCode = (int)resp.StatusCode;
                    _log.LogWarning(
                        "[ExtSocks5] Reset link HTTP {Code} on attempt {A}: {Body}",
                        statusCode, attempt, lastProviderNote);

                    if (statusCode is 401 or 403 or 407)
                    {
                        return new IpRotationResult(
                            false, _currentIp, oldIp,
                            string.Empty, string.Empty, false, 0, string.Empty,
                            $"Reset link rejected authentication (HTTP {statusCode}).");
                    }

                    int? retryAfterMs = TryExtractRetryAfterMs(resp) ?? TryExtractCooldownWaitMs(lastProviderNote);
                    if (attempt < _opts.MaxRotationRetries && retryAfterMs is int directCooldownMs)
                    {
                        await Task.Delay(directCooldownMs, ct);
                        continue;
                    }

                    if (statusCode == 429)
                    {
                        return new IpRotationResult(
                            false, _currentIp, oldIp,
                            string.Empty, string.Empty, false, 0, string.Empty,
                            $"Reset link rate-limited (HTTP 429): {lastProviderNote}");
                    }
                }

                // ── 2. Chờ proxy provider xoay xong & poll tới khi IP mới lên ─
                await Task.Delay(_opts.RotationWaitMs, ct);

                int subPolls = _opts.RotationWaitMs >= 1_000 ? 4 : 1;
                string newIp = string.Empty;
                for (int p = 0; p < subPolls; p++)
                {
                    try
                    {
                        newIp = await GetCurrentPublicIpAsync(ct);
                        if (!string.IsNullOrWhiteSpace(newIp))
                        {
                            _currentIp = newIp;
                            if (string.IsNullOrWhiteSpace(oldIp) ||
                                !string.Equals(newIp, oldIp, StringComparison.Ordinal))
                            {
                                break;
                            }
                        }
                    }
                    catch when (!ct.IsCancellationRequested && p < subPolls - 1)
                    {
                        // Modem PPPoE/4G đang reconnect ngắn — chờ nhịp tiếp theo
                    }

                    if (p < subPolls - 1)
                        await Task.Delay(2_000, ct);
                }

                bool changed = !string.IsNullOrWhiteSpace(newIp) &&
                               (string.IsNullOrWhiteSpace(oldIp) || !string.Equals(newIp, oldIp, StringComparison.Ordinal));
                _log.LogInformation(
                    "[ExtSocks5] Attempt {A}/{Max}: IP rotation {Old} → {New} ({Status})",
                    attempt, _opts.MaxRotationRetries, oldIp, newIp,
                    changed ? "CHANGED" : "SAME");

                if (changed)
                {
                    return new IpRotationResult(
                        Success:               true,
                        NewIp:                 newIp,
                        OldIp:                 oldIp,
                        Asn:                   string.Empty,   // IpAuditorService điền sau
                        Isp:                   string.Empty,
                        IsMobileOrResidential: true,            // IpAuditorService xác thực sau
                        LatencyMs:             0,
                        TimezoneId:            string.Empty,
                        FailureReason:         null
                    );
                }

                // IP chưa đổi (có thể đang vướng cooldown ngắn của nhà mạng proxy) — chờ thêm trước khi retry
                if (attempt < _opts.MaxRotationRetries)
                {
                    int cooldownWaitMs = TryExtractCooldownWaitMs(lastProviderNote) ?? _opts.RotationStabilizationMs;
                    await Task.Delay(cooldownWaitMs, ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[ExtSocks5] Rotation attempt {A} failed.", attempt);
                if (attempt == _opts.MaxRotationRetries)
                    return new IpRotationResult(
                        false, string.Empty, oldIp,
                        string.Empty, string.Empty, false, 0, string.Empty,
                        $"Rotation failed after {attempt} attempt(s): {ex.Message}");

                await Task.Delay(_opts.RotationStabilizationMs, ct);
            }
        }

        string detail = string.IsNullOrWhiteSpace(lastProviderNote) ? string.Empty : $" (API: {lastProviderNote})";
        return new IpRotationResult(
            false, _currentIp, oldIp,
            string.Empty, string.Empty, false, 0, string.Empty,
            $"IP unchanged after {_opts.MaxRotationRetries} rotation attempt(s){detail}");
    }

    private static int? TryExtractRetryAfterMs(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra is null) return null;

        TimeSpan? delta = ra.Delta;
        if (delta is null && ra.Date is DateTimeOffset whenUtc)
            delta = whenUtc - DateTimeOffset.UtcNow;

        if (delta is not TimeSpan d || d <= TimeSpan.Zero || d > TimeSpan.FromSeconds(65))
            return null;

        return (int)Math.Ceiling(d.TotalMilliseconds) + 500;
    }

    private static int? TryExtractCooldownWaitMs(string providerBody)
    {
        if (string.IsNullOrWhiteSpace(providerBody)) return null;
        // Tìm số giây chờ (1..65s) trong phản hồi JSON của các hãng proxy xoay VN
        for (int i = 0; i < providerBody.Length; i++)
        {
            if (!char.IsDigit(providerBody[i])) continue;
            int start = i;
            while (i < providerBody.Length && char.IsDigit(providerBody[i])) i++;
            if (int.TryParse(providerBody.AsSpan(start, i - start), out int sec) && sec is >= 1 and <= 65)
            {
                string lower = providerBody.ToLowerInvariant();
                if (lower.Contains("wait") || lower.Contains("next") || lower.Contains("cooldown") ||
                    lower.Contains("giây") || lower.Contains("giay") || lower.Contains("đợi") || lower.Contains("doi") || lower.Contains("chờ"))
                {
                    return (sec + 1) * 1_000;
                }
            }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // IUpstreamProxy — GetCurrentPublicIpAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Lấy IP công cộng hiện tại bằng cách đi qua chính upstream SOCKS5 proxy.
    /// Ưu tiên api.ipify.org (không bị giới hạn 45 req/phút) và dự phòng ip-api.com.
    /// </summary>
    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        try
        {
            using var fastCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fastCts.CancelAfter(8_000);
            using var socket = await ConnectUpstreamAsync("api.ipify.org", 80, fastCts.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            byte[] req = Encoding.ASCII.GetBytes(
                "GET /?format=text HTTP/1.1\r\nHost: api.ipify.org\r\nUser-Agent: curl/8.5.0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(req, fastCts.Token);
            await stream.FlushAsync(fastCts.Token);

            (int statusCode, string body) = await IpMetadataProbe.ReadHttpResponseFastAsync(stream, fastCts.Token);
            if (statusCode is >= 200 and < 300)
            {
                foreach (string line in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (IPAddress.TryParse(line, out _))
                    {
                        _currentIp = line;
                        return line;
                    }
                }
            }
        }
        catch when (!ct.IsCancellationRequested) { }

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (ctx, token) =>
            {
                var s = IPAddress.TryParse(_opts.Host, out var ip)
                    ? new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
                    : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, DualMode = true };
                try
                {
                    if (ip is not null)
                        await s.ConnectAsync(new IPEndPoint(ip, _opts.Port), token);
                    else
                        await s.ConnectAsync(_opts.Host, _opts.Port, token);
                    await Socks5UpstreamHandshake.ConnectAsync(
                        s, ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port,
                        _opts.Username, _opts.Password, token);
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
            }
        };

        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(12) };
        string json = await http.GetStringAsync("http://ip-api.com/json/?fields=query", ct);
        string parsed = ParseJsonField(json, "query");
        if (!string.IsNullOrWhiteSpace(parsed))
            _currentIp = parsed;
        return parsed;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string ParseJsonField(string json, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(field, out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString() ?? string.Empty;
        }
        catch { }
        return string.Empty;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// =============================================================================
// Options record
// =============================================================================

public sealed record ExternalSocks5Options(
    string Host,
    int    Port,
    string Username,
    string Password,
    string ResetLinkUrl,
    int    RotationWaitMs         = 15_000,
    int    MaxRotationRetries     = 3,
    int    RotationStabilizationMs = 2_000
);

// =============================================================================
// Socks5UpstreamHandshake — RFC 1928 + RFC 1929 upstream handshake
// =============================================================================

/// <summary>
/// SOCKS5 client-side handshake gửi lên upstream proxy.
/// Tên miền luôn được đẩy dưới dạng ATYP=0x03 — KHÔNG gọi Dns.GetHostAddressesAsync.
/// </summary>
internal static class Socks5UpstreamHandshake
{
    public static async ValueTask ConnectAsync(
        Socket socket,
        string targetHost,
        int    targetPort,
        string? username,
        string? password,
        CancellationToken ct)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        bool useAuth = !string.IsNullOrEmpty(username);

        // ── Greeting ──────────────────────────────────────────────────────────
        byte[] greeting = useAuth
            ? [0x05, 0x02, 0x00, 0x02] // NoAuth + UsernamePassword
            : [0x05, 0x01, 0x00];       // NoAuth only

        await stream.WriteAsync(greeting, ct);
        await stream.FlushAsync(ct);

        byte[] greetResp = new byte[2];
        await ReadExactAsync(stream, greetResp, ct);

        if (greetResp[0] != 0x05)
            throw new InvalidDataException($"SOCKS5 upstream: unexpected VER byte 0x{greetResp[0]:X2} in greeting response.");

        // ── Auth (RFC 1929) ───────────────────────────────────────────────────
        if (greetResp[1] == 0x02)
        {
            if (!useAuth)
                throw new InvalidOperationException("SOCKS5 upstream requires authentication but no credentials provided.");

            byte[] userBytes = Encoding.UTF8.GetBytes(username!);
            byte[] passBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
            if (userBytes.Length > 255 || passBytes.Length > 255)
                throw new ArgumentException("SOCKS5 RFC 1929 username/password cannot exceed 255 UTF-8 bytes.");

            byte[] authReq   = new byte[3 + userBytes.Length + passBytes.Length];
            authReq[0] = 0x01;                          // RFC 1929 version
            authReq[1] = (byte)userBytes.Length;
            userBytes.CopyTo(authReq, 2);
            authReq[2 + userBytes.Length] = (byte)passBytes.Length;
            passBytes.CopyTo(authReq, 3 + userBytes.Length);

            await stream.WriteAsync(authReq, ct);
            await stream.FlushAsync(ct);

            byte[] authResp = new byte[2];
            await ReadExactAsync(stream, authResp, ct);
            if (authResp[1] != 0x00)
                throw new InvalidOperationException(
                    $"SOCKS5 upstream authentication failed (STATUS=0x{authResp[1]:X2}).");
        }
        else if (greetResp[1] != 0x00)
        {
            throw new InvalidDataException(
                $"SOCKS5 upstream: no acceptable auth method (server returned 0x{greetResp[1]:X2}).");
        }

        // ── CONNECT request (domain — KHÔNG resolve cục bộ) ──────────────────
        byte[] connReq;
        if (IPAddress.TryParse(targetHost, out var literalTargetIp) &&
            literalTargetIp.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] ipv4 = literalTargetIp.GetAddressBytes();
            connReq =
            [
                0x05, 0x01, 0x00, 0x01,
                ipv4[0], ipv4[1], ipv4[2], ipv4[3],
                (byte)(targetPort >> 8), (byte)targetPort
            ];
        }
        else
        {
            byte[] domain = Encoding.ASCII.GetBytes(targetHost);
            if (domain.Length is 0 or > 255)
                throw new ArgumentException($"SOCKS5 domain '{targetHost}' exceeds 255 bytes or is empty.", nameof(targetHost));

            connReq = new byte[7 + domain.Length];
            connReq[0] = 0x05;                     // VER
            connReq[1] = 0x01;                     // CMD = CONNECT
            connReq[2] = 0x00;                     // RSV
            connReq[3] = 0x03;                     // ATYP = DOMAINNAME
            connReq[4] = (byte)domain.Length;
            domain.CopyTo(connReq, 5);
            connReq[5 + domain.Length]     = (byte)(targetPort >> 8);
            connReq[5 + domain.Length + 1] = (byte)targetPort;
        }

        await stream.WriteAsync(connReq, ct);
        await stream.FlushAsync(ct);

        // ── CONNECT response ──────────────────────────────────────────────────
        // VER(1) + REP(1) + RSV(1) + ATYP(1) → minimum 4 bytes; then addr + port
        byte[] respHdr = new byte[4];
        await ReadExactAsync(stream, respHdr, ct);

        if (respHdr[1] != 0x00)
            throw new SocketException(
                (int)SocketError.ConnectionRefused,
                $"SOCKS5 upstream CONNECT failed. REP=0x{respHdr[1]:X2}");

        // Skip BND.ADDR + BND.PORT (not used for relay)
        int addrLen = respHdr[3] switch
        {
            0x01 => 4,       // IPv4
            0x03 => -1,      // domain — length prefix follows
            0x04 => 16,      // IPv6
            _    => throw new InvalidDataException($"Unknown ATYP 0x{respHdr[3]:X2} in CONNECT response.")
        };

        if (addrLen == -1)
        {
            // Domain: read 1-byte length then the domain bytes
            byte[] lenBuf = new byte[1];
            await ReadExactAsync(stream, lenBuf, ct);
            addrLen = lenBuf[0];
        }

        byte[] bndAddr = new byte[addrLen + 2]; // addr + 2-byte port
        await ReadExactAsync(stream, bndAddr, ct);
    }

    private static async ValueTask ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        int r = 0;
        while (r < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(r), ct);
            if (n == 0) throw new EndOfStreamException("SOCKS5 upstream: connection closed prematurely.");
            r += n;
        }
    }
}
