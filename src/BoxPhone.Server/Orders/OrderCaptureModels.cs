using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Server.Orders;

public enum ClipboardCaptureKind
{
    Ignored = 0,
    OrderSn = 1,
    TrackingNumber = 2
}

public sealed record OrderCaptureOutcome(
    ClipboardCaptureKind Kind,
    bool                 IsNewOrder,
    ShopeeOrderEntity?   Order,
    string               Message);
