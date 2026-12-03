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
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Hubs;

[Authorize(Policy = BoxPhonePolicies.OperatorOrAdmin)]
public sealed class TelemetryHub : Hub
{
    public const string FleetAllGroup = "fleet:all";
    public static string ScopeGroup(string serial) => $"scope:{serial.Trim()}";

    public override async Task OnConnectedAsync()
    {
        if (DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(Context.User))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, FleetAllGroup);
        }
        else
        {
            foreach (string serial in DeviceAccessAuthorizer.GetAllowedSerials(Context.User))
                await Groups.AddToGroupAsync(Context.ConnectionId, ScopeGroup(serial));
        }

        await base.OnConnectedAsync();
    }

    // ---- Client → Server methods -------------------------------------------

    /// <summary>Subscribe to per-device events (optional fine-grained group).</summary>
    public Task JoinGroup(string serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial) ||
            !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
        {
            throw new HubException("Forbidden: device outside operator scope.");
        }
        return Groups.AddToGroupAsync(Context.ConnectionId, $"device:{serial}");
    }

    /// <summary>Unsubscribe from per-device events.</summary>
    public Task LeaveGroup(string serial)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, $"device:{serial}");

    // ---- Server → Client method names (called via IHubContext<TelemetryHub>) ---

    public static class ServerMethods
    {
        /// <summary>Payload: IReadOnlyList&lt;DeviceActorSnapshot&gt;</summary>
        public const string OnFleetStatus     = TelemetryEvents.OnFleetStatus;

        /// <summary>Payload: { serial, label, snapshotBase64 }</summary>
        public const string OnCaptchaDetected = TelemetryEvents.OnCaptchaDetected;

        /// <summary>Payload: ShopeeOrderEntity DTO pushed immediately when phone copies OrderSn or TrackingNumber.</summary>
        public const string OnNewOrderCaptured = TelemetryEvents.OnNewOrderCaptured;

        /// <summary>Payload: ShopeeOrderEntity DTO pushed when order tracking status updates.</summary>
        public const string OnOrderUpdated = TelemetryEvents.OnOrderUpdated;

        /// <summary>Payload: SessionResetProgressDto pushed at Steps 1/6 .. 6/6 of DeviceSessionResetOrchestrator.</summary>
        public const string OnSessionResetProgress = TelemetryEvents.OnSessionResetProgress;

        /// <summary>Payload: ShopeeAuthSessionSnapshot pushed when OTP/auth session state changes.</summary>
        public const string OnAuthSessionUpdated = TelemetryEvents.OnAuthSessionUpdated;
    }
}

