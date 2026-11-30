using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

public sealed record CarrierTrackingLookupResult(
    bool              Success,
    ShopeeOrderStatus Status,
    bool              IsFinalState,
    string            RawStatusText,
    string            CarrierCode);

public interface ICarrierTrackingAdapter
{
    string CarrierCode { get; }
    bool CanHandle(string carrierCode, string trackingNumber);
    Task<CarrierTrackingLookupResult?> QueryAsync(string trackingNumber, HttpClient http, CancellationToken ct);
}
