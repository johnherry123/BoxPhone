namespace BoxPhone.Runtime.Actors;

// =============================================================================
// Factory interfaces (implemented in Server/Transport layers)
// =============================================================================

/// <summary>Factory tạo IDeviceTransport cho từng serial.</summary>
public interface IDeviceTransportFactory
{
    ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct);
    ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct);
}
