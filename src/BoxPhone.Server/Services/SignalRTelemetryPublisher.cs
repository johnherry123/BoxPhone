// ===========================================================================
// BoxPhone.Server.Services - SignalRTelemetryPublisher
// Web adapter for the application-layer ITelemetryPublisher port.
// ===========================================================================
using Microsoft.AspNetCore.SignalR;
using BoxPhone.Server.Hubs;

namespace BoxPhone.Server.Services;

public sealed class SignalRTelemetryPublisher(IHubContext<TelemetryHub> hub) : ITelemetryPublisher
{
    public Task PublishAsync(string eventName, object? payload, CancellationToken ct = default)
        => hub.Clients.All.SendAsync(eventName, payload, ct);
}
