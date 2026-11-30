// ===========================================================================
// BoxPhone.Infrastructure.Persistence.Entities — Shopee Order, Account & T3 Entities
// ===========================================================================
namespace BoxPhone.Infrastructure.Persistence.Entities;

/// <summary>
/// Canonical 3-group Shopee order lifecycle status for operational tracking and T3 reconciliation.
/// </summary>
public enum ShopeeOrderStatus
{
    /// <summary>Đơn đang xác nhận / chuẩn bị / đang trong quá trình vận chuyển.</summary>
    InTransit = 0,

    /// <summary>Đơn được xác nhận giao thành công và hoàn thành (trạng thái kết thúc).</summary>
    ConfirmedCompleted = 1,

    /// <summary>Đơn bị hủy hoặc không giao thành công / hoàn hàng (trạng thái kết thúc).</summary>
    CancelledOrFailed = 2
}

/// <summary>
/// Maps a Shopee buyer account username to a physical BoxPhone device serial.
/// </summary>
public sealed class ShopeeAccountEntity
{
    public string         Id                   { get; set; } = Guid.NewGuid().ToString("N");
    public string         Username             { get; set; } = string.Empty;
    public string?        AssignedDeviceSerial { get; set; }
    public DateTimeOffset UpdatedUtc           { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Persisted Shopee order captured via reverse scrcpy clipboard stream and tracked to final state.
/// </summary>
public sealed class ShopeeOrderEntity
{
    /// <summary>14-character Shopee Order SN (Primary Key, max 32 chars).</summary>
    public string            OrderSn           { get; set; } = string.Empty;
    public string?           TrackingNumber    { get; set; }
    /// <summary>Carrier code: SPX, GHN, JT, VTP, OTHER.</summary>
    public string            CarrierCode       { get; set; } = string.Empty;
    public string            DeviceSerial      { get; set; } = string.Empty;
    public string            AccountUsername   { get; set; } = string.Empty;
    public string            ExitProxyIp       { get; set; } = string.Empty;
    /// <summary>Order date key formatted as yyyy-MM-dd in Asia/Ho_Chi_Minh (GMT+7).</summary>
    public string            OrderDateKey      { get; set; } = string.Empty;
    public ShopeeOrderStatus Status            { get; set; } = ShopeeOrderStatus.InTransit;
    public string            RawStatusText     { get; set; } = string.Empty;
    public bool              IsFinalState      { get; set; }
    public bool              SyncedToT3        { get; set; }
    public string            T3ReconcileStatus { get; set; } = "Pending";
    public string            T3ReconcileNote   { get; set; } = string.Empty;
    public string?           ProofImagePath    { get; set; }
    public DateTimeOffset    CreatedUtc        { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset    LastCheckedUtc    { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Time-limited Read-Only token allowing a Third-Party (T3) partner to inspect orders,
/// download daily Excel reports, and submit per-order reconciliation status.
/// </summary>
public sealed class T3ReconcileTokenEntity
{
    public string         Id          { get; set; } = string.Empty;
    public string         PartnerName { get; set; } = string.Empty;
    /// <summary>SHA-256 lowercase hex digest of the secret token (plaintext is never stored).</summary>
    public string         TokenHash   { get; set; } = string.Empty;
    /// <summary>Optional fixed date scope (yyyy-MM-dd); null/empty allows selecting date.</summary>
    public string?        DateFilter  { get; set; }
    public bool           IsActive    { get; set; } = true;
    public DateTimeOffset ExpiresUtc  { get; set; }
    public DateTimeOffset CreatedUtc  { get; set; } = DateTimeOffset.UtcNow;
}
