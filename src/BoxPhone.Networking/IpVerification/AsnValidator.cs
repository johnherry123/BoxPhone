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
using System.Text.Json;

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
        CancellationToken ct,
        string?           requiredCountryCode = BoxPhone.Shared.Abstractions.NetworkLinkPolicy.DefaultRequiredProxyCountry,
        bool              rejectProxyFlag     = true)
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

        // ── 2. Kiểm tra hosting / proxy / quốc gia (cứng) ─────────────────────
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

        if (rejectProxyFlag && meta.IsProxy)
        {
            return preliminary with
            {
                Success               = false,
                Asn                   = meta.Asn,
                Isp                   = meta.Isp,
                IsMobileOrResidential = false,
                FailureReason         = "IP is flagged as proxy/VPN (proxy=true)"
            };
        }

        if (!string.IsNullOrWhiteSpace(requiredCountryCode) &&
            !IsCountryMatch(meta.CountryCode, requiredCountryCode))
        {
            return preliminary with
            {
                Success               = false,
                Asn                   = meta.Asn,
                Isp                   = meta.Isp,
                IsMobileOrResidential = false,
                FailureReason         = $"IP country '{FormatCountry(meta.CountryCode)}' does not match required region '{requiredCountryCode.Trim().ToUpperInvariant()}'"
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
            IsMobileOrResidential = !IsDatacenterAsn(meta.Asn) && !meta.IsHosting && !(rejectProxyFlag && meta.IsProxy),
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
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (ctx, token) =>
            {
                var s = await proxy.ConnectUpstreamAsync(
                    ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, token);
                return new NetworkStream(s, ownsSocket: true);
            }
        };

        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(12) };
        string json    = await http.GetStringAsync(IpApiUrl, ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string status = GetJsonString(root, "status");
        if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
        {
            string msg = GetJsonString(root, "message");
            throw new InvalidOperationException(
                $"ip-api.com returned status='{status}': {msg}");
        }

        return new IpMetadata(
            Asn:         GetJsonString(root, "as"),
            Isp:         GetJsonString(root, "isp"),
            Timezone:    GetJsonString(root, "timezone"),
            CountryCode: GetJsonString(root, "countryCode"),
            IsMobile:    GetJsonBool(root, "mobile"),
            IsHosting:   GetJsonBool(root, "hosting"),
            IsProxy:     GetJsonBool(root, "proxy")
        );
    }

    /// <summary>
    /// Đo RTT bằng cách mở kết nối TCP tới google.com:443 qua proxy.
    /// </summary>
    private static async ValueTask<int> MeasureLatencyAsync(
        IUpstreamProxy proxy, CancellationToken ct)
    {
        using var latCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        latCts.CancelAfter(TimeSpan.FromSeconds(5));
        var sw = Stopwatch.StartNew();
        using var s = await proxy.ConnectUpstreamAsync("google.com", 443, latCts.Token);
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
    /// immediately if <paramref name="isHosting"/> or <paramref name="isProxy"/> is true,
    /// <paramref name="countryCode"/> fails <paramref name="requiredCountryCode"/>, ASN is empty/blacklisted,
    /// or ISP/Org is a known cloud host.
    /// </summary>
    public static void EnsureCleanMetadata(
        string  ip,
        string? asn,
        string? isp,
        string? org,
        bool    isHosting,
        bool    isProxy             = false,
        string? countryCode         = null,
        string? requiredCountryCode = null)
    {
        if (string.IsNullOrWhiteSpace(ip))
            throw new InvalidOperationException("IP rỗng — từ chối mở khóa HardKillSwitch.");

        if (isHosting)
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: thuộc dải Hosting/Datacenter (hosting=true, ASN='{asn}', ISP='{isp}', Org='{org}').");
        }

        if (isProxy)
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: bị gắn cờ Proxy/VPN (proxy=true, ASN='{asn}', ISP='{isp}', Org='{org}').");
        }

        if (!string.IsNullOrWhiteSpace(requiredCountryCode) &&
            !IsCountryMatch(countryCode, requiredCountryCode))
        {
            throw new InvalidOperationException(
                $"IP {ip} bị chặn cứng: quốc gia '{FormatCountry(countryCode)}' không khớp vùng yêu cầu ({requiredCountryCode.Trim().ToUpperInvariant()}).");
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

    private static bool IsCountryMatch(string? actualCountryCode, string requiredCountryCode)
        => !string.IsNullOrWhiteSpace(actualCountryCode) &&
           string.Equals(actualCountryCode.Trim(), requiredCountryCode.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string FormatCountry(string? countryCode)
        => string.IsNullOrWhiteSpace(countryCode) ? "unknown" : countryCode.Trim().ToUpperInvariant();

    private static bool IsTimezoneCompatible(string proxyTz, string deviceTz)
    {
        string p = NormalizeTzAlias(proxyTz);
        string d = NormalizeTzAlias(deviceTz);

        if (p.Equals(d, StringComparison.OrdinalIgnoreCase))
            return true;

        // So sánh UTC offset thực tại (bao gồm DST) — cho phép lệch ±1 giờ
        if (TryGetUtcOffsetHours(p, out double proxyOffset) &&
            TryGetUtcOffsetHours(d, out double deviceOffset))
        {
            return Math.Abs(proxyOffset - deviceOffset) <= 1.0;
        }

        return false;
    }

    private static string NormalizeTzAlias(string tz)
    {
        string trimmed = tz.Trim();
        return string.Equals(trimmed, "Asia/Saigon", StringComparison.OrdinalIgnoreCase)
            ? "Asia/Ho_Chi_Minh"
            : trimmed;
    }

    private static bool TryGetUtcOffsetHours(string tz, out double offsetHours)
    {
        offsetHours = 0;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(tz, out var tzi))
        {
            offsetHours = tzi.GetUtcOffset(DateTimeOffset.UtcNow).TotalHours;
            return true;
        }
        return false;
    }

    private static string GetJsonString(JsonElement root, string propName)
        => root.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String
            ? (p.GetString() ?? string.Empty)
            : string.Empty;

    private static bool GetJsonBool(JsonElement root, string propName)
        => root.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.True;
}

// =============================================================================
// Internal record
// =============================================================================

internal sealed record IpMetadata(
    string Asn,
    string Isp,
    string Timezone,
    string CountryCode,
    bool   IsMobile,
    bool   IsHosting,
    bool   IsProxy
);
