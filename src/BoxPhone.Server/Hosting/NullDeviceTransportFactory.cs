namespace BoxPhone.Server.Hosting;

/// <summary>Returns empty device list — fleet starts empty, discovers at runtime.</summary>
internal sealed class NullDeviceTransportFactory : IDeviceTransportFactory
{
    public ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct)
        => ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct)
        => throw new NotSupportedException(
            "NullDeviceTransportFactory: cannot create transport — register a real factory.");
}
