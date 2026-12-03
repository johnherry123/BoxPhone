// ===========================================================================
// BoxPhone.Application.Services — DeviceControlLeaseManager
//
// Prevents two operators (or an operator and a remote Customer Share viewer)
// from concurrently injecting conflicting touches, keys, or OTP text into the
// same Android device. Uses a clean per-device exclusive lease with TTL.
// ===========================================================================
using System.Collections.Concurrent;

namespace BoxPhone.Application.Services;

public sealed record DeviceControlLeaseSnapshot(
    string         DeviceSerial,
    bool           IsLocked,
    string?        HolderId,
    string?        HolderKind,
    DateTimeOffset? AcquiredUtc,
    DateTimeOffset? ExpiresUtc);

public sealed record ControlLeaseResult(
    bool                       Allowed,
    int                        StatusCode,
    string                     Message,
    DeviceControlLeaseSnapshot Lease);

public sealed class DeviceControlLeaseManager
{
    public static readonly TimeSpan DefaultLeaseTtl = TimeSpan.FromMinutes(5);

    private sealed class LeaseEntry
    {
        public string         HolderId { get; set; } = string.Empty;
        public string         HolderKind { get; set; } = string.Empty;
        public DateTimeOffset AcquiredUtc { get; set; }
        public DateTimeOffset ExpiresUtc { get; set; }
    }

    private readonly ConcurrentDictionary<string, LeaseEntry> _leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset>                     _utcNow;

    public DeviceControlLeaseManager(Func<DateTimeOffset>? utcNow = null)
        => _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

    public DeviceControlLeaseSnapshot GetSnapshot(string serial)
    {
        string clean = (serial ?? string.Empty).Trim();
        var now = _utcNow();
        if (_leases.TryGetValue(clean, out var entry))
        {
            lock (entry)
            {
                if (entry.ExpiresUtc > now)
                    return ToSnapshot(clean, entry);
            }
        }
        return new DeviceControlLeaseSnapshot(clean, false, null, null, null, null);
    }

    public ControlLeaseResult Acquire(
        string    serial,
        string    holderId,
        string    holderKind = "Operator",
        TimeSpan? ttl        = null,
        bool      forceTakeover = false)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return new ControlLeaseResult(false, 400, "Serial thiết bị không hợp lệ.", GetSnapshot(serial));
        if (string.IsNullOrWhiteSpace(holderId))
            return new ControlLeaseResult(false, 400, "Thiếu định danh chủ sở hữu điều khiển.", GetSnapshot(serial));

        string cleanSerial = serial.Trim();
        string cleanHolder = holderId.Trim();
        TimeSpan duration  = ttl is { Ticks: > 0 } ? ttl.Value : DefaultLeaseTtl;
        var now = _utcNow();

        var entry = _leases.GetOrAdd(cleanSerial, _ => new LeaseEntry());
        lock (entry)
        {
            bool activeByOther = entry.ExpiresUtc > now
                && !string.IsNullOrWhiteSpace(entry.HolderId)
                && !string.Equals(entry.HolderId, cleanHolder, StringComparison.OrdinalIgnoreCase);

            if (activeByOther && !forceTakeover)
            {
                return new ControlLeaseResult(
                    false,
                    423,
                    $"Thiết bị đang được điều khiển bởi {entry.HolderKind} ({entry.HolderId}) tới {entry.ExpiresUtc:HH:mm:ss}Z.",
                    ToSnapshot(cleanSerial, entry));
            }

            if (string.Equals(entry.HolderId, cleanHolder, StringComparison.OrdinalIgnoreCase) && entry.ExpiresUtc > now)
            {
                entry.ExpiresUtc = now + duration;
            }
            else
            {
                entry.HolderId    = cleanHolder;
                entry.HolderKind  = string.IsNullOrWhiteSpace(holderKind) ? "Operator" : holderKind.Trim();
                entry.AcquiredUtc = now;
                entry.ExpiresUtc  = now + duration;
            }

            return new ControlLeaseResult(true, 200, "Đã khóa quyền điều khiển thiết bị.", ToSnapshot(cleanSerial, entry));
        }
    }

    public bool CanControl(string serial, string? requesterId)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        string clean = serial.Trim();
        if (!_leases.TryGetValue(clean, out var entry)) return true;

        var now = _utcNow();
        lock (entry)
        {
            if (entry.ExpiresUtc <= now || string.IsNullOrWhiteSpace(entry.HolderId))
                return true;

            return !string.IsNullOrWhiteSpace(requesterId)
                && string.Equals(entry.HolderId, requesterId.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    public ControlLeaseResult Release(string serial, string? holderId = null, bool force = false)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            return new ControlLeaseResult(false, 400, "Serial thiết bị không hợp lệ.", GetSnapshot(serial));

        string clean = serial.Trim();
        var now = _utcNow();

        if (!_leases.TryGetValue(clean, out var entry))
            return new ControlLeaseResult(true, 200, "Thiết bị đang tự do.", GetSnapshot(clean));

        lock (entry)
        {
            bool activeByOther = entry.ExpiresUtc > now
                && !string.IsNullOrWhiteSpace(entry.HolderId)
                && !string.IsNullOrWhiteSpace(holderId)
                && !string.Equals(entry.HolderId, holderId.Trim(), StringComparison.OrdinalIgnoreCase);

            if (activeByOther && !force)
            {
                return new ControlLeaseResult(
                    false,
                    409,
                    $"Không thể mở khóa: quyền điều khiển thuộc về {entry.HolderId}.",
                    ToSnapshot(clean, entry));
            }

            entry.HolderId    = string.Empty;
            entry.HolderKind  = string.Empty;
            entry.ExpiresUtc  = DateTimeOffset.MinValue;
            return new ControlLeaseResult(true, 200, "Đã giải phóng quyền điều khiển.", ToSnapshot(clean, entry));
        }
    }

    private static DeviceControlLeaseSnapshot ToSnapshot(string serial, LeaseEntry e)
        => new(serial, true, e.HolderId, e.HolderKind, e.AcquiredUtc, e.ExpiresUtc);
}
