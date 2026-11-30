// ===========================================================================
// BoxPhone.Server.Hubs — SignalR Device Hub (Control + Status)
// ===========================================================================
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace BoxPhone.Server.Hubs;

/// <summary>
/// SignalR Hub cho điều khiển thiết bị và nhận status real-time.
/// Client gọi methods → Server xử lý.
/// Server push → Client nhận qua On(methodName).
/// </summary>
[Authorize]
public sealed class DeviceHub : Hub
{
    private readonly DeviceActorSupervisor _supervisor;
    private readonly ILogger<DeviceHub>    _log;

    public DeviceHub(DeviceActorSupervisor supervisor, ILogger<DeviceHub> log)
    {
        _supervisor = supervisor;
        _log        = log;
    }

    // ---- Client → Server methods ----------------------------------------

    /// <summary>Client gửi touch event từ WebUI canvas (tọa độ đã chuẩn hóa [0..1]).</summary>
    public async Task SendTouch(string serial, float normX, float normY, string phase)
    {
        if (string.IsNullOrWhiteSpace(serial) || !float.IsFinite(normX) || !float.IsFinite(normY))
            return;

        TouchPhase touchPhase = phase switch
        {
            "begin" => TouchPhase.Begin,
            "move"  => TouchPhase.Move,
            "end"   => TouchPhase.End,
            _       => TouchPhase.Move
        };

        var touch = new HardwareTouch(0, Math.Clamp(normX, 0f, 1f), Math.Clamp(normY, 0f, 1f), 180, touchPhase);
        await _supervisor.SendAsync(serial, new ActorMessage.InjectManualTouch(touch));
    }

    /// <summary>Client gửi key event.</summary>
    public async Task SendKey(string serial, int keyCode, bool isDown)
    {
        if (string.IsNullOrWhiteSpace(serial) || keyCode is <= 0 or > 350)
            return;

        var key = new HardwareKey((AndroidKeyCode)keyCode,
                                   isDown ? KeyAction.Down : KeyAction.Up);
        await _supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(key));
    }

    /// <summary>Khởi động workflow trên 1 thiết bị.</summary>
    public async Task StartWorkflow(string serial, string workflowId, string workflowJson)
    {
        bool sent = await _supervisor.SendAsync(serial,
            new ActorMessage.StartWorkflow(workflowId, workflowJson));
        if (!sent)
            _log.LogWarning("StartWorkflow: device {S} not found.", serial);
    }

    /// <summary>Dừng workflow trên 1 thiết bị.</summary>
    public async Task StopWorkflow(string serial)
        => await _supervisor.SendAsync(serial, new ActorMessage.StopWorkflow());

    /// <summary>Trigger xoay IP.</summary>
    public async Task TriggerIpRotation(string serial)
        => await _supervisor.SendAsync(serial, new ActorMessage.TriggerIpRotation());

    /// <summary>Reset circuit breaker (operator giải quyết captcha xong).</summary>
    public async Task ResetCircuitBreaker(string serial)
        => await _supervisor.SendAsync(serial, new ActorMessage.ResetCircuitBreaker());

    /// <summary>Lấy snapshot tất cả thiết bị.</summary>
    public Task<IReadOnlyList<DeviceActorSnapshot>> GetAllSnapshots()
        => Task.FromResult(_supervisor.GetAllSnapshots());

    // ---- Server → Client push (gọi từ AlertDispatcher) ------------------

    public static class ClientMethods
    {
        public const string OnDeviceStatus  = "OnDeviceStatus";
        public const string OnAlert         = "OnAlert";
        public const string OnIpChanged     = "OnIpChanged";
    }
}

