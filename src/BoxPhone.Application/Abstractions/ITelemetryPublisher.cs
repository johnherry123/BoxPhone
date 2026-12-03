// ===========================================================================
// BoxPhone.Application - ITelemetryPublisher
// Lets application services push live events to UI clients without knowing about SignalR.
// ===========================================================================
namespace BoxPhone.Application.Abstractions;

public interface ITelemetryPublisher
{
    Task PublishAsync(string eventName, object? payload, CancellationToken ct = default);
}

/// <summary>Event names pushed to browser clients (the web layer maps them to its transport).</summary>
public static class TelemetryEvents
{
    /// <summary>Payload: IReadOnlyList&lt;DeviceActorSnapshot&gt;</summary>
    public const string OnFleetStatus = "OnFleetStatus";

    /// <summary>Payload: { serial, label, snapshotBase64 }</summary>
    public const string OnCaptchaDetected = "OnCaptchaDetected";

    /// <summary>Payload: order DTO pushed immediately when the phone copies an OrderSn or tracking number.</summary>
    public const string OnNewOrderCaptured = "OnNewOrderCaptured";

    /// <summary>Payload: order DTO pushed when the tracking status changes.</summary>
    public const string OnOrderUpdated = "OnOrderUpdated";

    /// <summary>Payload: SessionResetProgressDto pushed at steps 1/6 .. 6/6.</summary>
    public const string OnSessionResetProgress = "OnSessionResetProgress";

    /// <summary>Payload: ShopeeAuthSessionSnapshot pushed on OTP/auth session state transitions.</summary>
    public const string OnAuthSessionUpdated = "OnAuthSessionUpdated";
}
