namespace BoxPhone.Runtime.Workflow;

/// <summary>Everything the engine needs from a physical phone. Implemented by the Server layer.</summary>
public interface IWorkflowDeviceOps
{
    ValueTask<string> ShellAsync(string serial, string command, CancellationToken ct);
    ValueTask<string> DumpUiXmlAsync(string serial, CancellationToken ct);
    /// <summary>Real device resolution in pixels (the space uiautomator bounds are expressed in).</summary>
    ValueTask<(int Width, int Height)> GetDeviceSizeAsync(string serial, CancellationToken ct);
    /// <summary>Touch with coordinates normalised 0..1.</summary>
    ValueTask InjectTouchAsync(string serial, HardwareTouch touch, CancellationToken ct);
    ValueTask InjectKeyAsync(string serial, HardwareKey key, CancellationToken ct);
    ValueTask InputTextAsync(string serial, string text, CancellationToken ct);
    /// <summary>True while the HardKillSwitch is engaged for this phone.</summary>
    bool IsNetworkLocked(string serial);
    /// <summary>Pins proxy rotation during non-idempotent critical sections (e.g. checkout).</summary>
    IDisposable PinProxyForCriticalSection(string serial) => NullPinLease.Instance;
}
