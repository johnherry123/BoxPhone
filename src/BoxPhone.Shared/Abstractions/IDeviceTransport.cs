using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

// ---------------------------------------------------------------------------
// Transport Abstractions
// ---------------------------------------------------------------------------

/// <summary>Abstraction tầng thấp nhất: giao tiếp trực tiếp với 1 thiết bị Android qua ADB socket.</summary>
public interface IDeviceTransport : IAsyncDisposable
{
    DeviceDescriptor Descriptor { get; }
    TransportState   State      { get; }
    IObservable<TransportState> StateChanges { get; }

    ValueTask ConnectAsync(CancellationToken ct = default);
    ValueTask DisconnectAsync(CancellationToken ct = default);

    /// <summary>Thực thi lệnh shell qua ADB raw socket. KHÔNG fork adb.exe.</summary>
    ValueTask<string> ShellAsync(string command, CancellationToken ct = default);

    /// <summary>Push file lên thiết bị qua ADB SYNC protocol.</summary>
    ValueTask PushFileAsync(ReadOnlyMemory<byte> data, string remotePath,
                            int permissions = 0x1A4, CancellationToken ct = default);
}
