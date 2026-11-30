namespace BoxPhone.Application.SessionReset;

public interface ISessionResetHardwareOperations
{
    ValueTask<string> ExecuteShellAsync(string serial, string command, CancellationToken ct);
    ValueTask PushFileAsync(string serial, string remotePath, byte[] data, string unixOctalMode, CancellationToken ct);
    Task<bool> EnsureUsbTunnelAsync(string serial, CancellationToken ct);
    IReadOnlyList<(string FileName, byte[] Bytes)> ResolvePackageApks(string packageName);
    Task<double?> MeasureFrameColorStdDevAsync(string serial, CancellationToken ct);
    long GetDecoderFrameCount(string serial) => 0;
    Task<double?> MeasureFreshFrameColorStdDevAsync(string serial, long? baselineFrameCount, CancellationToken ct)
        => MeasureFrameColorStdDevAsync(serial, ct);
}
