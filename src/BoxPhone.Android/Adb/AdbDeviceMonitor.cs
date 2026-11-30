// ===========================================================================
// BoxPhone.Android.Adb — Device Monitor
// Persistent host:track-devices stream — instant attach/detach detection,
// no polling. Exponential back-off reconnect on daemon restart.
// ===========================================================================
namespace BoxPhone.Android.Adb;

/// <summary>Represents a device plug/unplug event from ADB.</summary>
public sealed record DeviceAttachEvent(
    string Serial,
    bool   IsAttached,
    string State       // "device", "offline", "unauthorized", "recovery", …
);

/// <summary>
/// Keeps a persistent <c>host:track-devices</c> connection to the ADB daemon.
/// Emits <see cref="DeviceAttachEvent"/> the instant a device is attached or detached.
/// Automatically reconnects if the ADB daemon restarts (e.g. after USB replug).
/// </summary>
public sealed class AdbDeviceMonitor : IAsyncDisposable
{
    private readonly ILogger<AdbDeviceMonitor> _log;

    // Unbounded so publishers are never blocked; consumers are expected to keep up.
    private readonly Channel<DeviceAttachEvent> _eventChannel =
        Channel.CreateUnbounded<DeviceAttachEvent>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });

    private CancellationTokenSource? _cts;
    private Task?                    _monitorTask;

    // Last-known set of "ready" serials (state == "device")
    private readonly HashSet<string>            _knownDevices    = [];
    // All currently seen serials with any state
    private readonly Dictionary<string, string> _knownStates     = [];
    private readonly object                     _stateLock       = new();

    public ChannelReader<DeviceAttachEvent> Events => _eventChannel.Reader;

    public AdbDeviceMonitor(ILogger<AdbDeviceMonitor> log)
        => _log = log;

    // -------------------------------------------------------------------------

    public void Start()
    {
        lock (_stateLock)
        {
            if (_monitorTask is not null)
                throw new InvalidOperationException("AdbDeviceMonitor is already running.");

            _cts         = new CancellationTokenSource();
            _monitorTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
        }
        _log.LogInformation("AdbDeviceMonitor started.");
    }

    public async ValueTask StopAsync()
    {
        CancellationTokenSource? cts;
        Task? monitorTask;
        lock (_stateLock)
        {
            cts          = _cts;
            monitorTask  = _monitorTask;
            _cts         = null;
            _monitorTask = null;
        }
        if (cts is null) return;

        try
        {
            await cts.CancelAsync();
            if (monitorTask is not null)
            {
                try { await monitorTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            cts.Dispose();
        }
        _eventChannel.Writer.TryComplete();
        _log.LogInformation("AdbDeviceMonitor stopped.");
    }

    // -------------------------------------------------------------------------
    // Monitor loop — reconnects with exponential back-off
    // -------------------------------------------------------------------------

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        int delayMs = 500;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TrackDevicesAsync(ct);
                // If TrackDevicesAsync returns normally (stream closed cleanly), reset delay.
                delayMs = 500;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex,
                    "ADB monitor connection lost. Reconnecting in {Delay}ms...", delayMs);

                // All known devices effectively disappear when daemon restarts
                lock (_stateLock)
                {
                    foreach (string s in _knownDevices)
                        _eventChannel.Writer.TryWrite(new DeviceAttachEvent(s, false, "offline"));
                    _knownDevices.Clear();
                    _knownStates.Clear();
                }

                try { await Task.Delay(delayMs, ct); }
                catch (OperationCanceledException) { break; }

                delayMs = Math.Min(delayMs * 2, 10_000); // cap at 10 s
            }
        }
    }

    private async Task TrackDevicesAsync(CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        await socket.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, AdbConstants.AdbServerPort), ct);

        await using var stream = new NetworkStream(socket, ownsSocket: false);

        // Send "host:track-devices" using 4-hex-digit length framing
        const string Cmd = "host:track-devices";
        byte[] frame = new byte[4 + Cmd.Length];
        Encoding.ASCII.GetBytes(Cmd.Length.ToString("X4"), 0, 4, frame, 0);
        Encoding.ASCII.GetBytes(Cmd, 0, Cmd.Length, frame, 4);
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);

        // Expect OKAY
        byte[] ok = new byte[4];
        await ReadExactAsync(stream, ok.AsMemory(), ct);
        if (Encoding.ASCII.GetString(ok) != "OKAY")
            throw new AdbException("ADB daemon rejected host:track-devices.");

        _log.LogInformation("ADB track-devices stream active.");

        // The daemon now streams device-list updates forever.
        // Each update: 4-hex-byte length, then that many bytes of "\tstate\n" pairs.
        byte[] lenBuf = new byte[4];
        while (!ct.IsCancellationRequested)
        {
            await ReadExactAsync(stream, lenBuf.AsMemory(), ct);
            if (!int.TryParse(Encoding.ASCII.GetString(lenBuf), System.Globalization.NumberStyles.HexNumber, null, out int len) ||
                len < 0 || len > 1024 * 1024)
            {
                throw new AdbException("Invalid host:track-devices length prefix.");
            }

            string deviceList = string.Empty;
            if (len > 0)
            {
                byte[] data = new byte[len];
                await ReadExactAsync(stream, data.AsMemory(), ct);
                deviceList = Encoding.UTF8.GetString(data);
            }

            ProcessDeviceList(deviceList);
        }
    }

    private void ProcessDeviceList(string deviceList)
    {
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in deviceList.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\t');
            if (parts.Length >= 2)
                current[parts[0].Trim()] = parts[1].Trim();
        }

        lock (_stateLock)
        {
            // Detect newly attached or state-changed devices
            foreach (var (serial, state) in current)
            {
                bool wasReady = _knownDevices.Contains(serial);
                bool isReady  = state == "device";

                if (isReady && !wasReady)
                {
                    _knownDevices.Add(serial);
                    _log.LogInformation("Device ATTACHED (ready): {S}", serial);
                    _eventChannel.Writer.TryWrite(new DeviceAttachEvent(serial, true, state));
                }
                else if (!isReady && wasReady)
                {
                    _knownDevices.Remove(serial);
                    _log.LogWarning("Device now {State}: {S} (was ready)", state, serial);
                    _eventChannel.Writer.TryWrite(new DeviceAttachEvent(serial, false, state));
                }

                _knownStates[serial] = state;
            }

            // Detect fully removed devices
            var removed = new List<string>();
            foreach (string known in _knownStates.Keys)
                if (!current.ContainsKey(known))
                    removed.Add(known);

            foreach (string serial in removed)
            {
                _knownDevices.Remove(serial);
                _knownStates.Remove(serial);
                _log.LogWarning("Device DETACHED: {S}", serial);
                _eventChannel.Writer.TryWrite(new DeviceAttachEvent(serial, false, "detached"));
            }
        }
    }

    private static async ValueTask ReadExactAsync(Stream stream, Memory<byte> buf,
                                                   CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await stream.ReadAsync(buf.Slice(read), ct);
            if (n == 0)
                throw new EndOfStreamException("ADB monitor stream closed unexpectedly.");
            read += n;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
