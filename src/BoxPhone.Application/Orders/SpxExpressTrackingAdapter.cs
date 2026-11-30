using System.Net.Http.Headers;
using System.Text.Json;

namespace BoxPhone.Application.Orders;

/// <summary>
/// Real JSON tracking adapter for SPX Express Vietnam:
/// <c>https://spx.vn/api/v2/fleet_order/tracking/search?sls_tracking_number={tn}</c>.
/// </summary>
public sealed class SpxExpressTrackingAdapter : ICarrierTrackingAdapter
{
    public string CarrierCode => "SPX";

    public bool CanHandle(string carrierCode, string trackingNumber)
        => string.Equals(carrierCode, "SPX", StringComparison.OrdinalIgnoreCase)
        || trackingNumber.StartsWith("SPXVN", StringComparison.OrdinalIgnoreCase)
        || trackingNumber.StartsWith("VN", StringComparison.OrdinalIgnoreCase);

    public async Task<CarrierTrackingLookupResult?> QueryAsync(
        string trackingNumber, HttpClient http, CancellationToken ct)
    {
        string url = $"https://spx.vn/api/v2/fleet_order/tracking/search?sls_tracking_number={Uri.EscapeDataString(trackingNumber.Trim())}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        string json = await resp.Content.ReadAsStringAsync(ct);
        return ParseSpxTrackingJson(json);
    }

    public static CarrierTrackingLookupResult? ParseSpxTrackingJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("retcode", out var retCode) &&
            retCode.ValueKind == JsonValueKind.Number &&
            retCode.GetInt32() != 0)
        {
            return null;
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        string latestSummary = string.Empty;
        string milestoneName = string.Empty;

        if (data.TryGetProperty("sls_tracking_info", out var slsInfo) && slsInfo.ValueKind == JsonValueKind.Object)
        {
            if (slsInfo.TryGetProperty("records", out var records) &&
                records.ValueKind == JsonValueKind.Array &&
                records.GetArrayLength() > 0)
            {
                // SPX returns records ordered newest-first (index 0 is latest event)
                var latest = records[0];
                string buyerDesc = GetPropString(latest, "buyer_description");
                string desc      = GetPropString(latest, "description");
                string trkName   = GetPropString(latest, "tracking_name");
                milestoneName    = GetPropString(latest, "milestone_name");

                latestSummary = FirstNonEmpty(buyerDesc, desc, trkName, milestoneName);
            }
        }

        if (string.IsNullOrWhiteSpace(latestSummary))
        {
            latestSummary = FirstNonEmpty(
                GetPropString(data, "current_status"),
                GetPropString(data, "status"),
                milestoneName);
        }

        if (string.IsNullOrWhiteSpace(latestSummary))
            return null;

        string combined = string.IsNullOrWhiteSpace(milestoneName)
            ? latestSummary
            : $"{milestoneName}: {latestSummary}";

        var (status, isFinal) = ShopeeStatusMapper.ClassifyStatus(combined);
        return new CarrierTrackingLookupResult(true, status, isFinal, combined, "SPX");
    }

    private static string GetPropString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? string.Empty)
            : string.Empty;

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
}
