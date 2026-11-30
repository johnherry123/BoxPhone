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
