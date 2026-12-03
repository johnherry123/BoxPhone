// ===========================================================================
// BoxPhone.Server.Services - SignalRTelemetryPublisher
// Web adapter for the application-layer ITelemetryPublisher port.
// ===========================================================================
using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using BoxPhone.Server.Hubs;

namespace BoxPhone.Server.Services;

public sealed class SignalRTelemetryPublisher(IHubContext<TelemetryHub> hub) : ITelemetryPublisher
{
    public async Task PublishAsync(string eventName, object? payload, CancellationToken ct = default)
    {
        string? serial = TryExtractDeviceSerial(payload);
        if (!string.IsNullOrWhiteSpace(serial) && SecurityValidation.IsValidDeviceSerial(serial))
        {
            await hub.Clients.Groups([TelemetryHub.FleetAllGroup, TelemetryHub.ScopeGroup(serial)])
                .SendAsync(eventName, payload, ct);
            return;
        }

        await hub.Clients.Group(TelemetryHub.FleetAllGroup).SendAsync(eventName, payload, ct);
    }

    private static string? TryExtractDeviceSerial(object? payload)
    {
        if (payload is null) return null;
        var type = payload.GetType();
        PropertyInfo? prop = type.GetProperty("DeviceSerial", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                          ?? type.GetProperty("Serial", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        return prop?.GetValue(payload) as string;
    }
}
