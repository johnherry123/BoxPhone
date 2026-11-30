// ===========================================================================
// BoxPhone.Networking.Upstream — USB Dcom HiLink Proxy (Huawei 4G/5G USB Modem)
//
// Hỗ trợ:
//   • Bind tất cả socket ra đúng NIC của Dcom (tránh đi nhầm default route).
//   • Xoay IP qua HiLink XML API (192.168.8.1):
//       /api/webserver/SesTokInfo → SesInfo cookie + TokInfo CSRF token
//       /api/dialup/mobile-dataswitch  → Disconnect (0) → Reconnect (1)
//       /api/monitoring/status         → Poll ConnectionStatus = 901
//   • ConnectUpstreamAsync: bind socket → ConnectAsync(hostname, port)
//     OS resolver sẽ dùng Dcom NIC route — KHÔNG gọi Dns.GetHostAddressesAsync
//     trên default NIC; toàn bộ DNS đi qua gateway Dcom (192.168.8.1).
//
// DNS SAFETY NOTE:
//   Dcom là kết nối thẳng ra internet, không phải SOCKS5 proxy. DNS được
//   giải quyết bởi OS nhưng qua DNS server của Dcom (ISP 4G), không qua
//   default route. Đây là hành vi mong muốn — traffic = Dcom NIC.
// ===========================================================================
using System.Net.NetworkInformation;
using System.Text.Json;

namespace BoxPhone.Networking.Upstream;

public sealed class DcomHiLinkProxy : IUpstreamProxy, IAsyncDisposable
{
    private readonly ILogger<DcomHiLinkProxy> _log;
    private readonly DcomHiLinkOptions        _opts;

    public ProxyType Type          => ProxyType.DcomHiLink;
    public string    LocalBindIp   => _opts.LocalNicIp;
    public int       LocalBindPort => 0;

    private string _currentIp = string.Empty;

    // HiLink gateway (cố định cho tất cả modem Huawei)
    private const string HiLinkBase             = "http://192.168.8.1";
    private const string PathSessionToken       = "/api/webserver/SesTokInfo";
    private const string PathDataSwitch         = "/api/dialup/mobile-dataswitch";
    private const string PathMonitorStatus      = "/api/monitoring/status";
    private const int    PollIntervalMs         = 500;
    private const int    MaxPollAttempts        = 120; // 60s max wait

    public DcomHiLinkProxy(ILogger<DcomHiLinkProxy> log, DcomHiLinkOptions opts)
    {
        _log  = log;
        _opts = opts;
    }

    // -------------------------------------------------------------------------
    // IUpstreamProxy — ConnectUpstreamAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Mở kết nối TCP trực tiếp qua NIC Dcom tới (targetHost, targetPort).
    /// Socket được bind theo IP NIC của Dcom → OS route traffic qua Dcom NIC.
    /// DNS resolution (nếu targetHost là domain) xảy ra qua DNS của Dcom ISP.
    /// </summary>
    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        var (nicIp, dnsIp, ifIndex) = ResolveNicBinding();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };

        try
        {
            // Bind to Dcom NIC IP + set IP_UNICAST_IF to enforce strong-host routing on Windows
            PcVpnAdapterUpstream.BindSocketToVpnInterface(socket, nicIp, ifIndex);

            IPAddress targetIp;
            if (IPAddress.TryParse(targetHost, out var literalIp))
            {
                if (literalIp.AddressFamily != AddressFamily.InterNetwork)
                    throw new SocketException((int)SocketError.AddressFamilyNotSupported, "DcomHiLinkProxy is IPv4-only.");
                targetIp = literalIp;
            }
            else
            {
                // Resolve domain via bound TCP DNS query over the Dcom NIC (never default OS resolver)
                targetIp = await PcVpnAdapterUpstream.ResolveDomainOverBoundVpnSocketAsync(
                    targetHost, nicIp, dnsIp, ct, ifIndex);
            }

            await socket.ConnectAsync(new IPEndPoint(targetIp, targetPort), ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // IUpstreamProxy — RotateIpAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Xoay IP qua HiLink API trong khoảng ~3-10 giây:
    ///   1. Lấy SesInfo cookie + TokInfo CSRF token.
    ///   2. POST dataswitch=0 (disconnect).
    ///   3. Chờ 2s.
    ///   4. POST dataswitch=1 (reconnect).
    ///   5. Poll /monitoring/status cho đến khi ConnectionStatus=901.
    ///   6. Lấy IP mới.
    /// </summary>
    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        string oldIp = _currentIp;
        _log.LogInformation("[Dcom:{Nic}] Rotating IP via HiLink API...", _opts.LocalNicIp);

        bool disconnectedData = false;
        try
        {
            // Cookie container sống suốt phiên xoay IP
            var cookieJar = new System.Net.CookieContainer();
            using var hiLinkHttp = CreateHiLinkClient(cookieJar);

            // ── 1. Lấy CSRF token + SesInfo cookie ───────────────────────────
            (string sesInfo, string tokInfo) = await GetSessionTokenAsync(hiLinkHttp, cookieJar, ct);
            _log.LogDebug("[Dcom:{Nic}] Got TokInfo={Tok}, SesInfo={Ses}",
                           _opts.LocalNicIp, tokInfo, sesInfo);

            // ── 2. Disconnect (dataswitch = 0) ────────────────────────────────
            await SetDataSwitchAsync(hiLinkHttp, tokInfo, enable: false, ct);
            disconnectedData = true;
            await Task.Delay(2_000, ct);

            // ── 3. Reconnect (dataswitch = 1) → nhà mạng cấp IP mới ──────────
            await SetDataSwitchAsync(hiLinkHttp, tokInfo, enable: true, ct);
            disconnectedData = false;

            // ── 4. Poll cho đến khi kết nối lại ──────────────────────────────
            await WaitForConnectionAsync(hiLinkHttp, ct);

            // ── 5. Lấy IP mới (đi qua Dcom NIC) ─────────────────────────────
            // Delay thêm 3s để NIC hoàn tất cấu hình IP routing
            await Task.Delay(3_000, ct);
            string newIp = await GetCurrentPublicIpAsync(ct);
            _currentIp   = newIp;

            bool success = !string.IsNullOrWhiteSpace(newIp) && !string.Equals(newIp, oldIp, StringComparison.Ordinal);
            _log.LogInformation(
                "[Dcom:{Nic}] IP rotation: {Old} → {New} ({Status})",
                _opts.LocalNicIp, oldIp, newIp, success ? "CHANGED" : "SAME IP");

            return new IpRotationResult(
                Success:               success,
                NewIp:                 newIp,
                OldIp:                 oldIp,
                Asn:                   string.Empty,
                Isp:                   string.Empty,
                IsMobileOrResidential: true,
                LatencyMs:             0,
                TimezoneId:            string.Empty,
                FailureReason:         success ? null : "Same or empty IP after HiLink rotation");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "[Dcom:{Nic}] HiLink rotation failed.", _opts.LocalNicIp);
            return new IpRotationResult(
                false, string.Empty, oldIp,
                string.Empty, string.Empty, false, 0, string.Empty,
                $"HiLink rotation failed: {ex.Message}");
        }
        finally
        {
            if (disconnectedData)
            {
                try
                {
                    var recoveryJar = new System.Net.CookieContainer();
                    using var recoveryClient = CreateHiLinkClient(recoveryJar);
                    using var recCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var (_, tok) = await GetSessionTokenAsync(recoveryClient, recoveryJar, recCts.Token);
                    await SetDataSwitchAsync(recoveryClient, tok, enable: true, recCts.Token);
                }
                catch { }
            }
        }
    }

    // -------------------------------------------------------------------------
    // IUpstreamProxy — GetCurrentPublicIpAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Lấy IP công cộng bằng cách bind socket theo NIC Dcom, đi thẳng ra internet.
    /// </summary>
    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (ctx, token) =>
            {
                var sock = await ConnectUpstreamAsync(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, token);
                return new NetworkStream(sock, ownsSocket: true);
            }
        };

        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        string json = await http.GetStringAsync("http://ip-api.com/json/?fields=query", ct);
        return ParseJsonField(json, "query");
    }

    // -------------------------------------------------------------------------
    // HiLink API helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Lấy CSRF token (TokInfo) và SesInfo cookie từ HiLink gateway.
    /// Cookie SesInfo được đọc từ Set-Cookie header của response.
    /// </summary>
    private async ValueTask<(string SesInfo, string TokInfo)> GetSessionTokenAsync(
        HttpClient client, System.Net.CookieContainer cookieJar, CancellationToken ct)
    {
        var resp = await client.GetAsync(HiLinkBase + PathSessionToken, ct);
        resp.EnsureSuccessStatusCode();

        string xml = await resp.Content.ReadAsStringAsync(ct);
        var doc    = XDocument.Parse(xml);
        string tokInfo = doc.Root?.Element("TokInfo")?.Value ?? string.Empty;

        // SesInfo cookie đã được CookieContainer của handler tự động lưu
        // (SocketsHttpHandler với UseCookies=true + CookieContainer)
        var uri     = new Uri(HiLinkBase);
        string sesInfo = cookieJar.GetCookies(uri)["SessionID"]?.Value
                      ?? cookieJar.GetCookies(uri)["SesInfo"]?.Value
                      ?? string.Empty;

        if (string.IsNullOrEmpty(tokInfo))
            throw new InvalidOperationException("HiLink: could not retrieve TokInfo from SesTokInfo API.");

        return (sesInfo, tokInfo);
    }

    private async ValueTask SetDataSwitchAsync(
        HttpClient client, string token, bool enable, CancellationToken ct)
    {
        int value = enable ? 1 : 0;
        string body =
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            $"<request><dataswitch>{value}</dataswitch></request>";

        var req = new HttpRequestMessage(HttpMethod.Post, HiLinkBase + PathDataSwitch)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/xml")
        };

        // Huawei HiLink sử dụng cả hai header variant
        req.Headers.TryAddWithoutValidation("__RequestVerificationToken", token);
        req.Headers.TryAddWithoutValidation("_RequestVerificationToken",  token);

        var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        string respXml = await resp.Content.ReadAsStringAsync(ct);
        _log.LogDebug("[Dcom:{Nic}] dataswitch={V} response: {R}",
                       _opts.LocalNicIp, value, respXml.Length > 200 ? respXml[..200] : respXml);
    }

    /// <summary>
    /// Poll /monitoring/status mỗi 500ms cho đến khi ConnectionStatus=901 (Connected)
    /// hoặc hết thời gian chờ tối đa (MaxPollAttempts × PollIntervalMs = 60s).
    /// </summary>
    private async ValueTask WaitForConnectionAsync(HttpClient client, CancellationToken ct)
    {
        for (int i = 0; i < MaxPollAttempts; i++)
        {
            await Task.Delay(PollIntervalMs, ct);
            try
            {
                string xml     = await client.GetStringAsync(HiLinkBase + PathMonitorStatus, ct);
                var doc        = XDocument.Parse(xml);
                string? status = doc.Root?.Element("ConnectionStatus")?.Value;

                _log.LogDebug("[Dcom:{Nic}] ConnectionStatus={S} (poll {P}/{Max})",
                               _opts.LocalNicIp, status, i + 1, MaxPollAttempts);

                if (status == "901")
                {
                    _log.LogInformation(
                        "[Dcom:{Nic}] Reconnected (ConnectionStatus=901) after {Ms}ms.",
                        _opts.LocalNicIp, (i + 1) * PollIntervalMs);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Modem có thể tạm thời không phản hồi khi đang reconnect
                _log.LogDebug(ex, "[Dcom:{Nic}] Status poll error — retrying.", _opts.LocalNicIp);
            }
        }

        throw new TimeoutException(
            $"[Dcom:{_opts.LocalNicIp}] HiLink did not reconnect within " +
            $"{MaxPollAttempts * PollIntervalMs / 1000}s.");
    }

    /// <summary>
    /// Tạo HttpClient bind theo NIC Dcom với CookieContainer để lưu SesInfo.
    /// </summary>
    private HttpClient CreateHiLinkClient(System.Net.CookieContainer cookieJar)
    {
        var (nicIp, _, ifIndex) = ResolveNicBinding();
        var handler = new SocketsHttpHandler
        {
            UseCookies      = true,
            UseProxy        = false,
            CookieContainer = cookieJar,
            ConnectCallback = async (ctx, token) =>
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                        { NoDelay = true };
                try
                {
                    PcVpnAdapterUpstream.BindSocketToVpnInterface(s, nicIp, ifIndex);
                    await s.ConnectAsync(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, token);
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
            }
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private (IPAddress NicIp, IPAddress DnsIp, int InterfaceIndex) ResolveNicBinding()
    {
        var nicIp = IPAddress.Parse(_opts.LocalNicIp);
        var defaultDns = IPAddress.Parse("192.168.8.1");
        int ifIndex = 0;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var ipProps = nic.GetIPProperties();
                if (!ipProps.UnicastAddresses.Any(u => u.Address.Equals(nicIp)))
                    continue;

                ifIndex = ipProps.GetIPv4Properties()?.Index ?? 0;
                var nicDns = ipProps.DnsAddresses
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
                return (nicIp, nicDns ?? defaultDns, ifIndex);
            }
        }
        catch { }

        return (nicIp, defaultDns, ifIndex);
    }

    private static string ParseJsonField(string json, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(field, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? string.Empty;
        }
        catch { }
        return string.Empty;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// =============================================================================
// Options record
// =============================================================================

public sealed record DcomHiLinkOptions(
    string LocalNicIp              // IP của NIC card Dcom (ví dụ: "192.168.8.100")
);
