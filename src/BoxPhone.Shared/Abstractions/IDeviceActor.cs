using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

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
