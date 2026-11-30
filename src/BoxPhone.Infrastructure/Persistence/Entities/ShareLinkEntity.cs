// ===========================================================================
// BoxPhone.Infrastructure.Persistence.Entities — ShareLinkEntity
// Persistent customer-specific WebRTC viewing/control link with strict device
// isolation (customer ONLY sees assigned serials, 0 proxy/system settings).
// ===========================================================================
namespace BoxPhone.Infrastructure.Persistence.Entities;

public sealed class ShareLinkEntity
{
    public string          Id                { get; set; } = string.Empty;
    public string          SecretKey         { get; set; } = string.Empty;
    public string          SecretKeyHash     { get; set; } = string.Empty;
    public string          CustomerName      { get; set; } = string.Empty;
    public string          AllowedSerialsCsv { get; set; } = string.Empty;
    public bool            AllowControl      { get; set; }
    public bool            IsActive          { get; set; } = true;
    public DateTimeOffset? ExpiresUtc        { get; set; }
    public DateTimeOffset  CreatedUtc        { get; set; } = DateTimeOffset.UtcNow;
}
