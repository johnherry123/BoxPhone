// ===========================================================================
// BoxPhone.Server.Hubs — SignalR Device Hub (Control + Status)
// ===========================================================================
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Hubs;

/// <summary>
/// SignalR Hub cho điều khiển thiết bị và nhận status real-time.
/// Client gọi methods → Server xử lý.
/// Server push → Client nhận qua On(methodName).
/// </summary>
[Authorize(Policy = BoxPhonePolicies.OperatorOrAdmin)]
public sealed class DeviceHub : Hub
{
    private readonly DeviceActorSupervisor      _supervisor;
    private readonly ILogger<DeviceHub>         _log;
    private readonly ShopeeAuthSessionManager?  _authSessions;
    private readonly DeviceControlLeaseManager? _leases;

    public DeviceHub(
        DeviceActorSupervisor      supervisor,
        ILogger<DeviceHub>         log,
        ShopeeAuthSessionManager?  authSessions = null,
        DeviceControlLeaseManager? leases       = null)
    {
        _supervisor   = supervisor;
        _log          = log;
        _authSessions = authSessions;
        _leases       = leases;
    }

    private string ResolveClientId()
    {
        var http = Context?.GetHttpContext();
        string? explicitId = http?.Request.Query["clientId"].FirstOrDefault()
                          ?? http?.Request.Headers["X-Operator-Id"].FirstOrDefault()
                          ?? Context?.User?.Identity?.Name;
        return !string.IsNullOrWhiteSpace(explicitId)
            ? explicitId.Trim()
            : (!string.IsNullOrWhiteSpace(Context?.ConnectionId) ? Context.ConnectionId : "admin-default");
    }

    // ---- Client → Server methods ----------------------------------------

    /// <summary>Client gửi touch event từ WebUI canvas (tọa độ đã chuẩn hóa [0..1]).</summary>
    public async Task SendTouch(string serial, float normX, float normY, string phase)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial) || !float.IsFinite(normX) || !float.IsFinite(normY))
            return;
        if (Context is not null && !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
            throw new HubException("Forbidden: device outside operator scope.");
        if (_leases is not null && !_leases.CanControl(serial, ResolveClientId()))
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
        if (!SecurityValidation.IsValidDeviceSerial(serial) || keyCode is <= 0 or > 350)
            return;
        if (Context is not null && !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
            throw new HubException("Forbidden: device outside operator scope.");
        if (_leases is not null && !_leases.CanControl(serial, ResolveClientId()))
            return;

        var key = new HardwareKey((AndroidKeyCode)keyCode,
                                   isDown ? KeyAction.Down : KeyAction.Up);
        await _supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(key));
    }

    /// <summary>Khởi động workflow trên 1 thiết bị.</summary>
    public async Task StartWorkflow(string serial, string workflowId, string workflowJson)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            throw new HubException("Serial thiết bị không hợp lệ.");
        if (Context is not null && !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
            throw new HubException("Forbidden: device outside operator scope.");
        if (_authSessions?.IsAutomationBlocked(serial) == true)
            throw new HubException("Thiết bị đang khóa tự động hóa do phiên OTP hoặc lỗi F00/F01/CAPTCHA cần xử lý thủ công.");
        if (_leases is not null && !_leases.CanControl(serial, ResolveClientId()))
            throw new HubException("Thiết bị đang được khóa điều khiển bởi phiên khác.");

        bool sent = await _supervisor.SendAsync(serial,
            new ActorMessage.StartWorkflow(workflowId, workflowJson));
        if (!sent)
            _log.LogWarning("StartWorkflow: device {S} not found.", serial);
    }

    /// <summary>Dừng workflow trên 1 thiết bị.</summary>
    public async Task StopWorkflow(string serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            throw new HubException("Serial thiết bị không hợp lệ.");
        if (Context is not null && !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
            throw new HubException("Forbidden: device outside operator scope.");
        await _supervisor.SendAsync(serial, new ActorMessage.StopWorkflow());
    }

    /// <summary>Trigger xoay IP.</summary>
    public async Task TriggerIpRotation(string serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            throw new HubException("Serial thiết bị không hợp lệ.");
        if (Context is not null && !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
            throw new HubException("Forbidden: device outside operator scope.");
        if (_authSessions?.IsAuthSessionActive(serial) == true)
            throw new HubException("Thiết bị đang trong phiên đăng nhập OTP/xác minh — tạm khóa xoay IP.");
        await _supervisor.SendAsync(serial, new ActorMessage.TriggerIpRotation());
    }

    /// <summary>Reset circuit breaker (operator giải quyết captcha xong).</summary>
    public async Task ResetCircuitBreaker(string serial)
    {
        if (!SecurityValidation.IsValidDeviceSerial(serial))
            throw new HubException("Serial thiết bị không hợp lệ.");
        if (Context is not null && !DeviceAccessAuthorizer.CanAccessDevice(Context.User, serial))
            throw new HubException("Forbidden: device outside operator scope.");
        await _supervisor.SendAsync(serial, new ActorMessage.ResetCircuitBreaker());
    }

    /// <summary>Lấy snapshot tất cả thiết bị (lọc theo quyền thiết bị).</summary>
    public Task<IReadOnlyList<DeviceActorSnapshot>> GetAllSnapshots()
    {
        IReadOnlyList<DeviceActorSnapshot> filtered = DeviceAccessAuthorizer
            .FilterByScope(Context.User, _supervisor.GetAllSnapshots(), s => s.Serial)
            .ToList();
        return Task.FromResult(filtered);
    }

    // ---- Server → Client push (gọi từ AlertDispatcher) ------------------

    public static class ClientMethods
    {
        public const string OnDeviceStatus  = "OnDeviceStatus";
        public const string OnAlert         = "OnAlert";
        public const string OnIpChanged     = "OnIpChanged";
    }
}

