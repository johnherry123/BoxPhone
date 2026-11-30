// ===========================================================================
// BoxPhone.Runtime.Actors — Device Actor Supervisor
// Quản lý N Actor, restart khi crash, phân phát lệnh đa máy
// ===========================================================================
namespace BoxPhone.Runtime.Actors;

/// <summary>
/// Supervisor quản lý tất cả DeviceActor trong hệ thống.
/// Singleton — inject vào Server layer.
/// </summary>
public sealed class DeviceActorSupervisor : IAsyncDisposable
{
    private readonly ILogger<DeviceActorSupervisor>             _log;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeviceActor> _actors = new(StringComparer.OrdinalIgnoreCase);

    public DeviceActorSupervisor(ILogger<DeviceActorSupervisor> log) => _log = log;

    public void Register(DeviceActor actor)
    {
        _actors[actor.Serial] = actor;
        _log.LogInformation("Supervisor: Registered actor for {S}.", actor.Serial);
    }

    public bool TryGet(string serial, out DeviceActor? actor)
        => _actors.TryGetValue(serial, out actor);

    public IReadOnlyCollection<DeviceActor> All => (IReadOnlyCollection<DeviceActor>)_actors.Values;

    /// <summary>Gửi message đến tất cả actor (broadcast).</summary>
    public async ValueTask BroadcastAsync(ActorMessage message, CancellationToken ct = default)
    {
        var tasks = _actors.Values.Select(a => a.PostAsync(message, ct).AsTask());
        await Task.WhenAll(tasks);
    }

    /// <summary>Gửi message đến 1 actor cụ thể.</summary>
    public async ValueTask<bool> SendAsync(string serial, ActorMessage message, CancellationToken ct = default)
    {
        if (!_actors.TryGetValue(serial, out var actor)) return false;
        await actor.PostAsync(message, ct);
        return true;
    }

    public IReadOnlyList<DeviceActorSnapshot> GetAllSnapshots()
        => _actors.Values.Select(a => a.GetSnapshot()).ToList();

    public async ValueTask UnregisterAsync(string serial)
    {
        if (_actors.TryRemove(serial, out var actor))
        {
            await actor.DisposeAsync();
            _log.LogInformation("Supervisor: Unregistered actor for {S}.", serial);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var serial in _actors.Keys.ToList())
        {
            if (_actors.TryRemove(serial, out var actor))
            {
                try { await actor.DisposeAsync(); } catch { /* isolate per-actor disposal error */ }
            }
        }
        _actors.Clear();
    }
}
