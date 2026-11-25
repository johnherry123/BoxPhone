// ===========================================================================
// BoxPhone.Server.Hubs — TelemetryHub (SignalR)
//
// Server → Client push:
//   "OnFleetStatus"      – every 1 second: list<DeviceActorSnapshot>
//   "OnCaptchaDetected"  – immediate: { serial, label, snapshotBase64 }
//
// Client → Server:
//   JoinGroup(serial)    – subscribe to per-device events
//   LeaveGroup(serial)   – unsubscribe
// ===========================================================================
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace BoxPhone.Server.Hubs;

[Authorize]
public sealed class TelemetryHub : Hub
{
    // ---- Client → Server methods -------------------------------------------

    /// <summary>Subscribe to per-device events (optional fine-grained group).</summary>
    public Task JoinGroup(string serial)
        => Groups.AddToGroupAsync(Context.ConnectionId, $"device:{serial}");

    /// <summary>Unsubscribe from per-device events.</summary>
    public Task LeaveGroup(string serial)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, $"device:{serial}");

    // ---- Server → Client method names (called via IHubContext<TelemetryHub>) ---

    public static class ServerMethods
    {
        /// <summary>Payload: IReadOnlyList&lt;DeviceActorSnapshot&gt;</summary>
        public const string OnFleetStatus     = "OnFleetStatus";

        /// <summary>Payload: { serial, label, snapshotBase64 }</summary>
        public const string OnCaptchaDetected = "OnCaptchaDetected";
    }
}

