using System.Text.Json;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

/// <summary>
/// Extensible GiaoHangNhanh (GHN) adapter supporting GHN v2 shipping-order detail API.
/// </summary>
public sealed class GhnTrackingAdapter(IConfiguration? config = null) : ICarrierTrackingAdapter
{
    public string CarrierCode => "GHN";

    public bool CanHandle(string carrierCode, string trackingNumber)
        => string.Equals(carrierCode, "GHN", StringComparison.OrdinalIgnoreCase)
        || (trackingNumber.StartsWith('G') && trackingNumber.Length >= 8);

    public async Task<CarrierTrackingLookupResult?> QueryAsync(
        string trackingNumber, HttpClient http, CancellationToken ct)
    {
        string? token = config?["ShopeeOrders:GhnApiToken"];
        string endpoint = config?["ShopeeOrders:GhnEndpoint"]
            ?? "https://online-gateway.ghn.vn/shiip/public-api/v2/shipping-order/detail";

        if (string.IsNullOrWhiteSpace(token))
            return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("Token", token);
        req.Content = new StringContent(
            JsonSerializer.Serialize(new { order_code = trackingNumber.Trim() }),
            Encoding.UTF8,
            "application/json");

        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        string ghnStatus = data.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
            ? (st.GetString() ?? string.Empty)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(ghnStatus)) return null;

        var mapped = MapGhnStatusCode(ghnStatus);
        return new CarrierTrackingLookupResult(true, mapped.Status, mapped.IsFinal, $"GHN: {ghnStatus}", "GHN");
    }

    public static (ShopeeOrderStatus Status, bool IsFinal) MapGhnStatusCode(string ghnCode) =>
        ghnCode.Trim().ToLowerInvariant() switch
        {
            "delivered" => (ShopeeOrderStatus.ConfirmedCompleted, true),
            "cancel" or "returned" or "return" or "returning" or "return_transporting"
                or "return_sorting" or "return_fail" or "delivery_fail" or "damage" or "lost"
                => (ShopeeOrderStatus.CancelledOrFailed, true),
            _ => (ShopeeOrderStatus.InTransit, false)
        };
}
