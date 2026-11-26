// ===========================================================================
// BoxPhone.Networking.IpVerification — AsnValidator (Core Verification Engine)
//
// Quy tắc:
//   1. hosting=true  → hard reject.
//   2. ASN thuộc danh sách Datacenter/Cloud/VPN → hard reject.
//   3. Latency > 300ms → reject.
//   4. Timezone không tương thích (nếu deviceTimezone ≠ "") → reject.
//
// Whitelist ISP Việt Nam (tham khảo, không dùng để enforce — whitelist chỉ
// là thông tin log, blacklist ASN mới là điều kiện cứng):
//   AS7552  Viettel, AS45899 VNPT, AS38731 Viettel Group,
//   AS131429 CMC Telecom, AS24086 Mobifone, AS24597 Vinaphone, AS18403 FPT
// ===========================================================================
namespace BoxPhone.Networking.IpVerification;

public sealed class AsnValidator
{
    // ── Datacenter / Cloud / VPN / Hosting ASN blacklist ─────────────────────
    // Exact ASN token or prefix match (case-insensitive).
    private static readonly HashSet<string> DatacenterAsnPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Cloudflare
        "AS13335",
        // Amazon AWS
        "AS16509", "AS14618",
        // Google Cloud
        "AS15169", "AS396982",
        // Microsoft Azure
        "AS8075",
        // DigitalOcean
        "AS14061",
        // Vultr / Choopa
        "AS20473",
        // Linode / Akamai
        "AS63949", "AS20940",
        // OVH
        "AS16276",
        // Online.net / Scaleway
        "AS12876",
        // SoftLayer / IBM
        "AS36351",
        // Namecheap / EIG
        "AS46606",
        // GoDaddy
        "AS26496",
        // Fastly
        "AS54113",
        // Oracle Cloud
        "AS31898",
        // Hetzner
        "AS24940",
        // Leaseweb
        "AS28753", "AS60781",
        // Zenlayer
        "AS21859",
        // Contabo / M247 / Datacamp / Alibaba / Tencent Cloud
        "AS51167", "AS9009", "AS60068", "AS45102", "AS132203", "AS44477"
    };

    private static readonly string[] HostingKeywords =
    [
        "Datacenter", "Data Center", "Hosting", "Cloud", "DigitalOcean",
        "Vultr", "Choopa", "Linode", "Hetzner", "OVH", "Contabo", "Leaseweb",
        "Amazon.com", "Amazon Technologies", "AWS", "Google Cloud", "Microsoft Corporation",
        "M247", "Datacamp", "CDN77", "Scaleway", "Oracle Corporation", "Alibaba"
    ];

    // ── Latency threshold (user spec: 300ms) ──────────────────────────────────
    private const int MaxLatencyMs = 300;

    // ── ip-api.com query fields ───────────────────────────────────────────────
    private const string IpApiUrl =
        "http://ip-api.com/json/?fields=status,message,countryCode,isp,org,as,hosting,proxy,query,timezone";

    // -------------------------------------------------------------------------
    // Core verification
    // -------------------------------------------------------------------------

    /// <summary>
    /// Xác thực và làm giàu IpRotationResult với metadata từ ip-api.com.
    /// Mọi truy vấn HTTP đi xuyên qua <paramref name="proxy"/> để không rò rỉ IP server.
    /// </summary>
    public async ValueTask<IpRotationResult> VerifyAndEnrichAsync(
        IpRotationResult  preliminary,
        string            deviceTimezone,
        IUpstreamProxy    proxy,
        CancellationToken ct)
    {
        // ── 1. Lấy metadata IP ────────────────────────────────────────────────
        IpMetadata meta;
        try
        {
            meta = await FetchIpMetadataAsync(proxy, ct);
        }
        catch (Exception ex)
        {
            return preliminary with
            {
                Success       = false,
                FailureReason = $"Failed to fetch IP metadata: {ex.Message}"
            };
        }

        // ── 2. Kiểm tra hosting flag (cứng) ───────────────────────────────────
        if (meta.IsHosting)
        {
            return preliminary with
            {
                Success               = false,
                Asn                   = meta.Asn,
                Isp                   = meta.Isp,
                IsMobileOrResidential = false,
                FailureReason         = $"IP is a hosting/datacenter address (hosting=true)"
            };
        }

        // ── 3. Kiểm tra ASN blacklist ─────────────────────────────────────────
        if (IsDatacenterAsn(meta.Asn))
        {
            return preliminary with
            {
                Success               = false,
                Asn                   = meta.Asn,
                Isp                   = meta.Isp,
                IsMobileOrResidential = false,
                FailureReason         = $"Datacenter ASN detected: {meta.Asn}"
            };
        }

        // ── 4. Đo latency thực tế qua proxy ──────────────────────────────────
        int latencyMs;
        try
        {
            latencyMs = await MeasureLatencyAsync(proxy, ct);
        }
        catch (Exception ex)
        {
            return preliminary with
            {
                Success       = false,
                Asn           = meta.Asn,
                Isp           = meta.Isp,
                FailureReason = $"Latency measurement failed: {ex.Message}"
            };
        }

        if (latencyMs > MaxLatencyMs)
        {
            return preliminary with
            {
                Success       = false,
                Asn           = meta.Asn,
                Isp           = meta.Isp,
                LatencyMs     = latencyMs,
                FailureReason = $"Latency too high: {latencyMs}ms (max {MaxLatencyMs}ms)"
            };
        }

        // ── 5. Kiểm tra timezone ──────────────────────────────────────────────
        if (!string.IsNullOrEmpty(deviceTimezone) && !string.IsNullOrEmpty(meta.Timezone))
        {
            if (!IsTimezoneCompatible(meta.Timezone, deviceTimezone))
            {
                return preliminary with
                {
                    Success       = false,
                    Asn           = meta.Asn,
                    Isp           = meta.Isp,
                    LatencyMs     = latencyMs,
                    TimezoneId    = meta.Timezone,
                    FailureReason =
                        $"Timezone mismatch: proxy={meta.Timezone}, device={deviceTimezone}"
                };
            }
        }

        // ── 6. Tất cả kiểm định đều qua ──────────────────────────────────────
        return preliminary with
        {
            Success               = true,
            Asn                   = meta.Asn,
            Isp                   = meta.Isp,
            IsMobileOrResidential = !IsDatacenterAsn(meta.Asn) && !meta.IsHosting,
            LatencyMs             = latencyMs,
            TimezoneId            = meta.Timezone,
            FailureReason         = null
        };
    }

    // -------------------------------------------------------------------------
    // Internal logic
    // -------------------------------------------------------------------------

    private static async ValueTask<IpMetadata> FetchIpMetadataAsync(
        IUpstreamProxy proxy, CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (ctx, token) =>
            {
                var s = await proxy.ConnectUpstreamAsync(
                    ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, token);
                return new NetworkStream(s, ownsSocket: true);
            }
        };

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        string json    = await http.GetStringAsync(IpApiUrl, ct);

        // Kiểm tra status field
        string status = ExtractJsonStringField(json, "status");
        if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
        {
            string msg = ExtractJsonStringField(json, "message");
            throw new InvalidOperationException(
                $"ip-api.com returned status='{status}': {msg}");
        }

        return new IpMetadata(
            Asn:       ExtractJsonStringField(json, "as"),
            Isp:       ExtractJsonStringField(json, "isp"),
            Timezone:  ExtractJsonStringField(json, "timezone"),
            IsMobile:  json.Contains("\"mobile\":true",   StringComparison.Ordinal),
            IsHosting: json.Contains("\"hosting\":true",  StringComparison.Ordinal),
            IsProxy:   json.Contains("\"proxy\":true",    StringComparison.Ordinal)
        );
    }

    /// <summary>
    /// Đo RTT bằng cách mở kết nối TCP tới google.com:443 qua proxy.
    /// </summary>
    private static async ValueTask<int> MeasureLatencyAsync(
        IUpstreamProxy proxy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var s = await proxy.ConnectUpstreamAsync("google.com", 443, ct);
        sw.Stop();
        return (int)sw.ElapsedMilliseconds;
    }

    public static bool IsDatacenterAsn(string asn)
    {
        if (string.IsNullOrWhiteSpace(asn)) return false;
        string trimmed = asn.Trim();
        string firstToken = trimmed.Split([' ', '\t', ',', '-'], StringSplitOptions.RemoveEmptyEntries)[0];
        if (firstToken.All(char.IsDigit))
            firstToken = "AS" + firstToken;

        if (DatacenterAsnPrefixes.Contains(firstToken))
            return true;

        foreach (string prefix in DatacenterAsnPrefixes)
        {
            if (trimmed.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsHostingOrgOrIsp(string? isp, string? org)
    {
        foreach (string kw in HostingKeywords)
        {
            if ((!string.IsNullOrWhiteSpace(isp) && isp.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(org) && org.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Enforces strict Residential/Mobile IP hygiene: throws <see cref="InvalidOperationException"/>
    /// immediately if <paramref name="isHosting"/> is true, ASN is empty/blacklisted, or ISP/Org is a known cloud host.
    /// </summary>
    public static void EnsureCleanMetadata(
        string  ip,
        string? asn,
        string? isp,
        string? org,
        bool    isHosting)
    {
        if (string.IsNullOrWhiteSpace(ip))
            throw new InvalidOperationException("IP rỗng — từ chối mở khóa HardKillSwitch.");

        if (isHosting)
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: thuộc dải Hosting/Datacenter (hosting=true, ASN='{asn}', ISP='{isp}', Org='{org}').");
        }

        if (string.IsNullOrWhiteSpace(asn))
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: không xác thực được thông tin ASN từ nguồn kiểm định.");
        }

        if (IsDatacenterAsn(asn) || (!string.IsNullOrWhiteSpace(org) && IsDatacenterAsn(org)))
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: ASN nằm trong danh sách cấm Datacenter/Cloud/VPN ({asn}).");
        }

        if (IsHostingOrgOrIsp(isp, org))
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: tổ chức phát hành thuộc Datacenter/Cloud (ISP='{isp}', Org='{org}').");
        }
    }

    private static bool IsTimezoneCompatible(string proxyTz, string deviceTz)
    {
        if (proxyTz.Equals(deviceTz, StringComparison.OrdinalIgnoreCase))
            return true;

        // Thử so sánh UTC offset — cho phép lệch ±1 giờ
        if (TryGetUtcOffsetHours(proxyTz,  out double proxyOffset) &&
            TryGetUtcOffsetHours(deviceTz, out double deviceOffset))
        {
            return Math.Abs(proxyOffset - deviceOffset) <= 1.0;
        }

        // Fallback: Levenshtein distance ≤ 3
        return LevenshteinDistance(proxyTz, deviceTz) <= 3;
    }

    private static bool TryGetUtcOffsetHours(string tz, out double offsetHours)
    {
        offsetHours = 0;
        try
        {
            var tzi = TimeZoneInfo.FindSystemTimeZoneById(tz);
            offsetHours = tzi.BaseUtcOffset.TotalHours;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ExtractJsonStringField(string json, string field)
    {
        string key   = $"\"{field}\":\"";
        int    start = json.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        start += key.Length;
        int end = json.IndexOf('"', start);
        return end > start ? json[start..end] : string.Empty;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        int[,] d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;
        for (int i = 1; i <= n; i++)
        for (int j = 1; j <= m; j++)
            d[i, j] = Math.Min(
                Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                d[i - 1, j - 1] + (a[i - 1] != b[j - 1] ? 1 : 0));
        return d[n, m];
    }
}

// =============================================================================
// Internal record
// =============================================================================

internal sealed record IpMetadata(
    string Asn,
    string Isp,
    string Timezone,
    bool   IsMobile,
    bool   IsHosting,
    bool   IsProxy
);
