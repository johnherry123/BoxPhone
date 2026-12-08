using System.Net.Security;
using System.Text.Json;
using BoxPhone.Networking.IpVerification;

namespace BoxPhone.Networking.Upstream;

/// <summary>
/// Queries public IP, ISP, Org, ASN, Hosting/Proxy flags, and Timezone strictly through an
/// <see cref="IUpstreamProxy"/> and validates clean Residential/Mobile status via <see cref="AsnValidator"/>.
/// If <c>ip-api.com</c> returns HTTP 429 or is unreachable, falls back to HTTPS ASN providers
/// (<c>https://ipwho.is/</c> and <c>https://ipinfo.io/json</c>) over the same proxy socket —
/// NEVER blindly marks an unverified IP as clean.
/// </summary>
public static class IpMetadataProbe
{
    private const string IpApiQueryPath =
        "/json/?fields=status,countryCode,timezone,isp,org,as,hosting,proxy,query";

    public sealed record IpMeta(
        string Ip,
        string Isp,
        string Asn,
        string Timezone,
        string CountryCode,
        int    LatencyMs,
        string Org       = "",
        bool   IsHosting = false,
        bool   IsProxy   = false);

    public static async ValueTask<IpMeta> QueryViaProxyAsync(
        IUpstreamProxy    proxy,
        CancellationToken ct,
        string?           requiredCountryCode = BoxPhone.Shared.Abstractions.NetworkLinkPolicy.DefaultRequiredProxyCountry,
        bool              rejectProxyFlag     = true)
    {
        IpMeta? resolved = null;
        Exception? lastProbeError = null;

        // 1. Primary provider: ip-api.com with full ASN + hosting + proxy + org fields
        try
        {
            resolved = await TryQueryIpApiViaProxyAsync(proxy, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            lastProbeError = ex;
        }

        // 2. Fallback #1 on HTTP 429 / port 80 block: https://ipwho.is/ via proxy TLS socket
        if (resolved is null)
        {
            try
            {
                resolved = await TryQueryIpWhoIsViaProxyAsync(proxy, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastProbeError = ex;
            }
        }

        // 3. Fallback #2: https://ipinfo.io/json via proxy TLS socket
        if (resolved is null)
        {
            try
            {
                resolved = await TryQueryIpInfoViaProxyAsync(proxy, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastProbeError = ex;
            }
        }

        if (resolved is null || string.IsNullOrWhiteSpace(resolved.Ip))
        {
            throw new InvalidOperationException(
                $"Không thể kiểm định ASN/Hosting của Proxy từ tất cả nguồn xác thực ({lastProbeError?.Message ?? "no response"}) — Giữ khóa cứng HardKillSwitch!",
                lastProbeError);
        }

        // 4. Mandatory hard validation via AsnValidator: rejects hosting=true, proxy/vpn=true, country mismatch & Datacenter/Cloud ASNs
        AsnValidator.EnsureCleanMetadata(
            ip:                  resolved.Ip,
            asn:                 resolved.Asn,
            isp:                 resolved.Isp,
            org:                 resolved.Org,
            isHosting:           resolved.IsHosting,
            isProxy:             rejectProxyFlag && resolved.IsProxy,
            countryCode:         resolved.CountryCode,
            requiredCountryCode: requiredCountryCode);

        return resolved;
    }

    private static async ValueTask<IpMeta?> TryQueryIpApiViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        using var ipApiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ipApiCts.CancelAfter(5_000);

        var sw = Stopwatch.StartNew();
        using var socket = await proxy.ConnectUpstreamAsync("ip-api.com", 80, ipApiCts.Token);
        await using var stream = new NetworkStream(socket, ownsSocket: false);

        byte[] req = Encoding.ASCII.GetBytes(
            $"GET {IpApiQueryPath} HTTP/1.1\r\n" +
            "Host: ip-api.com\r\nUser-Agent: curl/8.5.0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req, ipApiCts.Token);
        await stream.FlushAsync(ipApiCts.Token);

        (int statusCode, string body) = await ReadHttpResponseFastAsync(stream, ipApiCts.Token);
        sw.Stop();

        if (statusCode == 429)
            throw new HttpRequestException("ip-api.com rate limited (HTTP 429).");
        if (statusCode is < 200 or >= 300)
            throw new HttpRequestException($"ip-api.com returned HTTP {statusCode}.");

        int idx = body.IndexOf('{');
        if (idx < 0) return null;

        var meta = ParseIpApiJson(body[idx..], (int)sw.ElapsedMilliseconds, requireSuccessStatus: true);
        return string.IsNullOrWhiteSpace(meta.Ip) ? null : meta;
    }

    private static async ValueTask<IpMeta?> TryQueryIpWhoIsViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tlsCts.CancelAfter(6_000);

        var sw = Stopwatch.StartNew();
        string body = await QueryHttpsJsonViaProxyAsync(proxy, "ipwho.is", "/", tlsCts.Token);
        sw.Stop();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.TryGetProperty("success", out var okProp) && okProp.ValueKind == JsonValueKind.False)
            return null;

        string ip = GetString(root, "ip");
        if (string.IsNullOrWhiteSpace(ip)) return null;

        string cc = GetString(root, "country_code");
        string tz = string.Empty;
        if (root.TryGetProperty("timezone", out var tzObj) && tzObj.ValueKind == JsonValueKind.Object)
            tz = GetString(tzObj, "id");

        string asn = string.Empty;
        string isp = string.Empty;
        string org = string.Empty;
        if (root.TryGetProperty("connection", out var connObj) && connObj.ValueKind == JsonValueKind.Object)
        {
            isp = GetString(connObj, "isp");
            org = GetString(connObj, "org");
            if (connObj.TryGetProperty("asn", out var asnProp))
            {
                string asnNum = asnProp.ValueKind == JsonValueKind.Number
                    ? asnProp.GetInt64().ToString()
                    : (asnProp.GetString() ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(asnNum))
                {
                    string prefix = asnNum.StartsWith("AS", StringComparison.OrdinalIgnoreCase) ? asnNum : $"AS{asnNum}";
                    string label  = !string.IsNullOrWhiteSpace(org) ? org : isp;
                    asn = string.IsNullOrWhiteSpace(label) ? prefix : $"{prefix} {label}";
                }
            }
        }

        bool isHosting = false;
        bool isProxy   = false;
        if (root.TryGetProperty("security", out var secObj) && secObj.ValueKind == JsonValueKind.Object)
        {
            isHosting = GetBool(secObj, "hosting");
            isProxy   = GetBool(secObj, "proxy") || GetBool(secObj, "vpn");
        }

        tz = NormalizeVietnamTimezone(cc, tz);
        return new IpMeta(ip, string.IsNullOrWhiteSpace(isp) ? org : isp, asn, tz, cc, (int)sw.ElapsedMilliseconds, org, isHosting, isProxy);
    }

    private static async ValueTask<IpMeta?> TryQueryIpInfoViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tlsCts.CancelAfter(6_000);

        var sw = Stopwatch.StartNew();
        string body = await QueryHttpsJsonViaProxyAsync(proxy, "ipinfo.io", "/json", tlsCts.Token);
        sw.Stop();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        string ip  = GetString(root, "ip");
        if (string.IsNullOrWhiteSpace(ip)) return null;

        string cc  = GetString(root, "country");
        string tz  = NormalizeVietnamTimezone(cc, GetString(root, "timezone"));
        string org = GetString(root, "org"); // Format: "AS7552 Viettel Group"

        bool isHosting = false;
        bool isProxy   = false;
        if (root.TryGetProperty("privacy", out var privObj) && privObj.ValueKind == JsonValueKind.Object)
        {
            isHosting = GetBool(privObj, "hosting");
            isProxy   = GetBool(privObj, "proxy") || GetBool(privObj, "vpn");
        }

        return new IpMeta(ip, org, org, tz, cc, (int)sw.ElapsedMilliseconds, org, isHosting, isProxy);
    }

    private static async ValueTask<string> QueryHttpsJsonViaProxyAsync(
        IUpstreamProxy proxy, string host, string path, CancellationToken ct)
    {
        using var socket = await proxy.ConnectUpstreamAsync(host, 443, ct);
        await using var rawStream = new NetworkStream(socket, ownsSocket: false);
        await using var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true);
        await tlsStream.AuthenticateAsClientAsync(host, null, System.Security.Authentication.SslProtocols.None, checkCertificateRevocation: false);

        byte[] req = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\n" +
            $"Host: {host}\r\n" +
            "Accept: application/json\r\n" +
            "User-Agent: curl/8.5.0\r\n" +
            "Connection: close\r\n\r\n");

        await tlsStream.WriteAsync(req, ct);
        await tlsStream.FlushAsync(ct);

        (int statusCode, string body) = await ReadHttpResponseFastAsync(tlsStream, ct);
        if (statusCode is < 200 or >= 300)
            throw new HttpRequestException($"{host} returned HTTP {statusCode}.");

        int idx = body.IndexOf('{');
        int end = body.LastIndexOf('}');
        if (idx < 0 || end < idx)
            throw new InvalidDataException($"{host} did not return valid JSON.");

        return body[idx..(end + 1)];
    }

    internal static async ValueTask<string> ReadHttpBodyFastAsync(Stream stream, CancellationToken ct)
    {
        var (_, body) = await ReadHttpResponseFastAsync(stream, ct);
        return body;
    }

    /// <summary>
    /// Reads an HTTP/1.1 status code + response body without waiting for TCP FIN when an upstream
    /// proxy keeps Proxy-Connection alive despite Connection: close.
    /// </summary>
    internal static async ValueTask<(int StatusCode, string Body)> ReadHttpResponseFastAsync(Stream stream, CancellationToken ct)
    {
        byte[] buf = new byte[16_384];
        int total = 0;
        int headerEnd = -1;
        int contentLength = -1;
        int statusCode = 200;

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
                        string[] lines = hdrs.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        if (lines.Length > 0)
                        {
                            string[] statusParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (statusParts.Length >= 2 && int.TryParse(statusParts[1], out int parsedCode))
                                statusCode = parsedCode;
                        }
                        foreach (string line in lines)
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

                if (contentLength < 0 && bodyBytes > 0)
                {
                    string partial = Encoding.UTF8.GetString(buf, headerEnd, bodyBytes);
                    if (HasBalancedJsonObject(partial) || partial.EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal))
                        break;
                }
            }
        }

        if (headerEnd < 0 || headerEnd >= total)
            return (statusCode, string.Empty);

        int take = contentLength >= 0 ? Math.Min(contentLength, total - headerEnd) : (total - headerEnd);
        return (statusCode, Encoding.UTF8.GetString(buf, headerEnd, take).Trim());
    }

    private static bool HasBalancedJsonObject(string text)
    {
        int start = text.IndexOf('{');
        if (start < 0) return false;
        int depth = 0;
        bool inStr = false;
        bool esc = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (esc) { esc = false; continue; }
            if (c == '\\') { esc = true; continue; }
            if (c == '"') { inStr = !inStr; continue; }
            if (inStr) continue;
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return true;
            }
        }
        return false;
    }

    public static async ValueTask<IpMeta> QueryDirectAsync(HttpClient http, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string j = await http.GetStringAsync(
            $"http://ip-api.com{IpApiQueryPath}", ct);
        sw.Stop();
        return ParseIpApiJson(j, (int)sw.ElapsedMilliseconds, requireSuccessStatus: false);
    }

    internal static IpMeta ParseIpApiJson(string json, int latencyMs, bool requireSuccessStatus)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string status = GetString(root, "status");
        if (requireSuccessStatus && !string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
            return new IpMeta(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, latencyMs);

        string cc = GetString(root, "countryCode");
        string tz = NormalizeVietnamTimezone(cc, GetString(root, "timezone"));

        return new IpMeta(
            Ip:          GetString(root, "query"),
            Isp:         GetString(root, "isp"),
            Asn:         GetString(root, "as"),
            Timezone:    tz,
            CountryCode: cc,
            LatencyMs:   latencyMs,
            Org:         GetString(root, "org"),
            IsHosting:   GetBool(root, "hosting"),
            IsProxy:     GetBool(root, "proxy"));
    }

    private static string NormalizeVietnamTimezone(string cc, string tz)
    {
        if (string.Equals(cc, "VN", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(tz) || string.Equals(tz, "Asia/Bangkok", StringComparison.OrdinalIgnoreCase)))
        {
            return "Asia/Ho_Chi_Minh";
        }
        return tz;
    }

    private static string GetString(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String
            ? (p.GetString() ?? string.Empty)
            : string.Empty;

    private static bool GetBool(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.True;
}
