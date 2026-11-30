using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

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
