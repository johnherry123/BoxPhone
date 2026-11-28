// ===========================================================================
// BoxPhone.Shared — Core Abstractions (Cross-layer Interfaces)
// ===========================================================================
using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

// ---------------------------------------------------------------------------
// Transport Abstractions
// ---------------------------------------------------------------------------

/// <summary>Abstraction tầng thấp nhất: giao tiếp trực tiếp với 1 thiết bị Android qua ADB socket.</summary>
public interface IDeviceTransport : IAsyncDisposable
{
    DeviceDescriptor Descriptor { get; }
    TransportState   State      { get; }
    IObservable<TransportState> StateChanges { get; }

    ValueTask ConnectAsync(CancellationToken ct = default);
    ValueTask DisconnectAsync(CancellationToken ct = default);

    /// <summary>Thực thi lệnh shell qua ADB raw socket. KHÔNG fork adb.exe.</summary>
    ValueTask<string> ShellAsync(string command, CancellationToken ct = default);

    /// <summary>Push file lên thiết bị qua ADB SYNC protocol.</summary>
    ValueTask PushFileAsync(ReadOnlyMemory<byte> data, string remotePath,
                            int permissions = 0x1A4, CancellationToken ct = default);
}

/// <summary>Nguồn phát khung hình H.264 từ scrcpy-server.</summary>
public interface IVideoFrameSource
{
    ChannelReader<H264NalUnit> NalUnits { get; }
    ValueTask StartAsync(CancellationToken ct = default);
    ValueTask StopAsync(CancellationToken ct = default);
}

/// <summary>Nhận lệnh đầu vào phần cứng (UHID / eventX). KHÔNG dùng adb shell input.</summary>
public interface IHardwareInputSink
{
    ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default);
    ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Networking Abstractions
// ---------------------------------------------------------------------------

/// <summary>Kill-Switch dưới 1ms: đóng sập TẤT CẢ socket của 1 thiết bị.</summary>
public interface IKillSwitch
{
    KillSwitchState State { get; }
    void Engage(string deviceSerial, KillReason reason);
    void Release(string deviceSerial);
    void Register(string deviceSerial, Socket socket);
    void Unregister(string deviceSerial, Socket socket);
}

/// <summary>SOCKS5 bridge nội bộ cho 1 thiết bị.</summary>
public interface IProxyTunnelBridge : IAsyncDisposable
{
    string DeviceSerial { get; }
    int    ListenPort   { get; }
    ValueTask StartAsync(CancellationToken ct = default);
    ValueTask StopAsync(CancellationToken ct = default);
}

/// <summary>No-op pin lease for upstream proxies that do not support rotation pinning.</summary>
public sealed class NullPinLease : IDisposable
{
    public static readonly NullPinLease Instance = new();
    public void Dispose() { }
}

/// <summary>Nguồn proxy thượng nguồn (External SOCKS5 hoặc USB Dcom HiLink).</summary>
public interface IUpstreamProxy
{
    ProxyType Type          { get; }
    string    LocalBindIp   { get; }
    int       LocalBindPort { get; }

    bool IsPinned => false;
    IDisposable PinForCriticalWorkflow() => NullPinLease.Instance;

    ValueTask<Socket> ConnectUpstreamAsync(string targetHost, int targetPort, CancellationToken ct);
    ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default);
    ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default);
}

// ---------------------------------------------------------------------------
// Runtime Abstractions
// ---------------------------------------------------------------------------

/// <summary>Nhân Actor quản lý vòng đời 1 thiết bị vật lý.</summary>
public interface IDeviceActor
{
    string               Serial  { get; }
    DeviceLifecycleState State   { get; }
    IObservable<DeviceLifecycleState> StateChanges { get; }

    ValueTask PostAsync(ActorMessage message, CancellationToken ct = default);
    DeviceActorSnapshot GetSnapshot();
}

/// <summary>Discriminated union tất cả message gửi vào mailbox Actor.</summary>
public abstract record ActorMessage
{
    public sealed record StartWorkflow(string WorkflowId, string WorkflowJson) : ActorMessage;
    public sealed record StopWorkflow  : ActorMessage;
    /// <summary>Posted by the actor's own workflow runner when a run ends (success, failure or step error).</summary>
    public sealed record WorkflowFinished(string WorkflowId, bool Success, string? Error, int FailedStep) : ActorMessage;
    public sealed record TriggerIpRotation : ActorMessage;
    public sealed record ResetCircuitBreaker : ActorMessage;
    public sealed record InjectManualTouch(HardwareTouch Touch) : ActorMessage;
    public sealed record InjectManualKey(HardwareKey Key) : ActorMessage;
    public sealed record Shutdown : ActorMessage;
}

/// <summary>Engine sinh tọa độ và quỹ đạo chạm mô phỏng sinh học.</summary>
public interface IHumanizerEngine
{
    HardwareTouch SampleTouchPoint(RectangleF boundingBox, int slotId = 0);
    IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)> SampleSwipeSequence(
        PointF from, PointF to, SwipeProfile profile);
    TimeSpan SampleHoldDuration();
}

/// <summary>Hồ sơ cấu hình một thao tác vuốt.</summary>
public sealed record SwipeProfile(
    int   MinStepCount,
    int   MaxStepCount,
    float AccelPhaseFraction,
    float DecelPhaseFraction
)
{
    public static readonly SwipeProfile Default = new(18, 32, 0.25f, 0.30f);
    public static readonly SwipeProfile Fast    = new(10, 18, 0.20f, 0.20f);
}

/// <summary>Engine suy luận ONNX nhận diện phần tử UI và captcha.</summary>
public interface IVisionEngine : IAsyncDisposable
{
    ValueTask<IReadOnlyList<DetectionResult>> DetectAsync(
        H264NalUnit frame, string[] classFilter, CancellationToken ct = default);

    bool         IsCaptchaFrame(H264NalUnit frame);
    AppErrorCode DetectErrorCode(H264NalUnit frame);
}

