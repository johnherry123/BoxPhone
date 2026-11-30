using System.Text.Json;

namespace BoxPhone.Application.Orders;

/// <summary>
/// Extensible J&amp;T Express Vietnam adapter (84xxxxxxxxxx waybills).
/// </summary>
public sealed class JtExpressTrackingAdapter(IConfiguration? config = null) : ICarrierTrackingAdapter
{
    public string CarrierCode => "JT";

    public bool CanHandle(string carrierCode, string trackingNumber)
        => string.Equals(carrierCode, "JT", StringComparison.OrdinalIgnoreCase)
        || (trackingNumber.StartsWith("84", StringComparison.Ordinal) && trackingNumber.Length is >= 12 and <= 14 && trackingNumber.All(char.IsDigit));

    public async Task<CarrierTrackingLookupResult?> QueryAsync(
        string trackingNumber, HttpClient http, CancellationToken ct)
    {
        string? endpointTemplate = config?["ShopeeOrders:JtTrackingUrlTemplate"];
        if (string.IsNullOrWhiteSpace(endpointTemplate))
            return null;

        string url = endpointTemplate.Replace("{tn}", Uri.EscapeDataString(trackingNumber.Trim()), StringComparison.OrdinalIgnoreCase);
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string statusText = root.TryGetProperty("statusText", out var st) && st.ValueKind == JsonValueKind.String
            ? (st.GetString() ?? string.Empty)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(statusText)) return null;

        var (status, isFinal) = ShopeeStatusMapper.ClassifyStatus(statusText);
        return new CarrierTrackingLookupResult(true, status, isFinal, $"J&T: {statusText}", "JT");
    }
}
