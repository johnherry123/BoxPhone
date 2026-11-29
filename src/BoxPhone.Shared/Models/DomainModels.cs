// ===========================================================================
// BoxPhone.Shared — Core Data Models & Domain Records
// ===========================================================================
namespace BoxPhone.Shared.Models;

/// <summary>Mô tả định danh và cấu hình kết nối của một thiết bị vật lý.</summary>
public sealed record DeviceDescriptor(
    string Serial,          // ADB serial (ví dụ: "R3CT90XXXX" hoặc USB serial)
    string Model,           // "SM-N960F"
    string Manufacturer,    // "Samsung"
    int    ScreenWidth,     // pixel
    int    ScreenHeight,    // pixel
    int    ReversePort,     // Cổng reverse ADB trên PC (10801..10899)
    string LocalProxyHost = "127.0.0.1"  // Từ góc nhìn điện thoại
);

/// <summary>Một đơn vị H.264 NAL unit nhận được từ scrcpy-server.</summary>
public sealed record H264NalUnit(
    ReadOnlyMemory<byte> Data,
    long                 PresentationTimestampUs,
    bool                 IsKeyFrame,
    int                  Width,
    int                  Height
);

/// <summary>Sự kiện chạm phần cứng (đa điểm).</summary>
public sealed record HardwareTouch(
    int        SlotId,       // Multi-touch slot [0..9]
    float      NormX,        // [0.0 .. 1.0]
    float      NormY,        // [0.0 .. 1.0]
    int        PressureRaw,  // [0 .. 255]
    TouchPhase Phase
);

/// <summary>Sự kiện bàn phím phần cứng.</summary>
public sealed record HardwareKey(
    AndroidKeyCode KeyCode,
    KeyAction      Action,
    int            RepeatCount = 0
);

public enum TouchPhase  { Begin, Move, End }
public enum KeyAction   { Down, Up }

/// <summary>Keycode Android quan trọng.</summary>
public enum AndroidKeyCode : int
{
    Back   = 4,
    Home   = 3,
    Menu   = 82,
    Power  = 26,
    Enter  = 66,
    Delete = 67
}

/// <summary>Trạng thái vòng đời Transport tầng thấp.</summary>
public enum TransportState
{
    Disconnected,
    Connecting,
    AdbHandshaked,
    ReversePortEstablished,
    ScrcpyRunning,
    Ready,
    Faulted
}

/// <summary>Trạng thái vòng đời Device Actor cấp cao.</summary>
public enum DeviceLifecycleState
{
    Offline,
    Bootstrapping,
    Idle,
    Ready,
    RunningWorkflow,
    WaitingForIpRotation,
    ResettingSession,
    CaptchaDetected,
    Faulted,
    ShuttingDown
}

/// <summary>Snapshot trạng thái tức thời của một Device Actor.</summary>
public sealed record DeviceActorSnapshot(
    string               Serial,
    DeviceLifecycleState State,
    string               CurrentProxyIp,
    int                  CurrentProxyLatencyMs,
    string               ActiveWorkflowId,
    int                  WorkflowStepIndex,
    DateTimeOffset       LastActivityUtc,
    int                  CircuitBreakerTripCount
);

/// <summary>Kết quả xoay IP.</summary>
public sealed record IpRotationResult(
    bool   Success,
    string NewIp,
    string OldIp,
    string Asn,
    string Isp,
    bool   IsMobileOrResidential,
    int    LatencyMs,
    string TimezoneId,
    string? FailureReason = null
);

/// <summary>Loại proxy thượng nguồn (tất cả đều định tuyến từ PC qua cáp USB xuống điện thoại).</summary>
public enum ProxyType { ExternalSocks5, DcomHiLink, ExternalHttp, DirectPc, PcVpnAdapter }

/// <summary>Lý do kích hoạt Kill-Switch.</summary>
public enum KillReason
{
    ProxyDisconnected,
    IpRotationInProgress,
    AsnValidationFailed,
    TimezoneCheckFailed,
    LatencyCheckFailed,
    ManualOverride
}

/// <summary>Trạng thái Kill-Switch.</summary>
public enum KillSwitchState { Active, Released }

/// <summary>Kết quả phát hiện từ ONNX.</summary>
public sealed record DetectionResult(
    string     ClassName,
    float      Confidence,
    RectangleF BoundingBox   // Chuẩn hóa [0..1]
);

/// <summary>Mã lỗi Shopee/TikTok phát hiện từ Vision AI.</summary>
public enum AppErrorCode { None, F01, D01, M01, M02, Unknown }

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

