// ===========================================================================
// BoxPhone.Server.Services — Alert Dispatcher
// Phát SignalR alert khi Circuit Breaker trip / IP fail / ...
// ===========================================================================
using Microsoft.AspNetCore.SignalR;
using BoxPhone.Server.Hubs;

namespace BoxPhone.Server.Services;

public sealed class AlertDispatcher
{
    private readonly IHubContext<DeviceHub> _hub;
    private readonly ILogger<AlertDispatcher> _log;

    public AlertDispatcher(IHubContext<DeviceHub> hub, ILogger<AlertDispatcher> log)
    {
        _hub = hub;
        _log = log;
    }

    public async ValueTask DispatchAsync(DeviceAlert alert)
    {
        _log.LogWarning("ALERT [{S}] {T}: {D}", alert.DeviceSerial, alert.Type, alert.Detail);
        await _hub.Clients.All.SendAsync(DeviceHub.ClientMethods.OnAlert, alert);
    }
}

