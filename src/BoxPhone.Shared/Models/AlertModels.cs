namespace BoxPhone.Shared.Models;

/// <summary>Mã lỗi Shopee/TikTok phát hiện từ Vision AI.</summary>
public enum AppErrorCode { None, F01, D01, M01, M02, Unknown, F00 }

/// <summary>Alert gửi qua SignalR khi có sự kiện khẩn cấp.</summary>
public sealed record DeviceAlert(
    string         DeviceSerial,
    AlertType      Type,
    string         Detail,
    byte[]?        FrameSnapshot,
    DateTimeOffset TimestampUtc
);

public enum AlertType
{
    CaptchaDetected,
    ErrorCodeFound,
    IpRotationFailed,
    TransportFaulted,
    CircuitBreakerTripped,
    ManualInterventionRequired
}
