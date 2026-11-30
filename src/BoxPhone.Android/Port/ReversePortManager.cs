// ===========================================================================
// BoxPhone.Android.Port — Reverse Port Manager
// Quản lý ánh xạ cổng ngược USB: Phone:10800 → PC:108XX
// ===========================================================================
using System.Collections.Concurrent;
using BoxPhone.Android.Adb;

namespace BoxPhone.Android.Port;

public sealed class ReversePortManager
{
    private readonly ILogger<ReversePortManager> _log;
    private readonly AdbSmartSocketClient         _adb;

    // Port pool: 10801 → 10899 (tối đa 99 thiết bị đồng thời)
    private const int PortRangeStart = 10801;
    private const int PortRangeEnd   = 10899;
    private const int PhonePort      = 10800;

    private readonly object                         _lock         = new();
    private readonly HashSet<int>                   _usedPorts    = [];
    private readonly Dictionary<string, int>        _serialToPort = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _serialOps = new(StringComparer.Ordinal);

    public ReversePortManager(ILogger<ReversePortManager> log, AdbSmartSocketClient adb)
    {
        _log = log;
        _adb = adb;
    }

    /// <summary>Cấp phát port và thiết lập reverse forwarding cho 1 thiết bị.</summary>
    public async ValueTask<int> AllocateAndSetupAsync(string serial, CancellationToken ct)
    {
        var gate = _serialOps.GetOrAdd(serial, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            int port = AllocatePort(serial);
            _log.LogInformation("[{S}] Setting up reverse port {Phone}→{Pc}...", serial, PhonePort, port);

            bool success = false;
            try
            {
                success = await _adb.SetupReversePortAsync(serial, PhonePort, port, ct);
            }
            catch
            {
                ReleasePort(serial);
                throw;
            }

            if (!success)
            {
                ReleasePort(serial);
                throw new InvalidOperationException(
                    $"Failed to setup reverse port for {serial}. ADB returned failure.");
            }

            _log.LogInformation("[{S}] Reverse port established: Phone:{Phone} → PC:{Pc}",
                                 serial, PhonePort, port);
            return port;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Giải phóng và xóa reverse port forwarding.</summary>
    public async ValueTask ReleaseAsync(string serial, CancellationToken ct)
    {
        var gate = _serialOps.GetOrAdd(serial, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            int port;
            lock (_lock)
            {
                if (!_serialToPort.TryGetValue(serial, out port)) return;
            }

            try
            {
                await _adb.RemoveReversePortAsync(serial, PhonePort, ct);
                _log.LogInformation("[{S}] Reverse port {P} released.", serial, port);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[{S}] Failed to remove reverse port {P} from ADB.", serial, port);
            }
            finally
            {
                ReleasePort(serial);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public int? GetPort(string serial)
    {
        lock (_lock)
        {
            return _serialToPort.TryGetValue(serial, out var p) ? p : null;
        }
    }

    private int AllocatePort(string serial)
    {
        lock (_lock)
        {
            if (_serialToPort.TryGetValue(serial, out var existing)) return existing;

            for (int p = PortRangeStart; p <= PortRangeEnd; p++)
            {
                if (!_usedPorts.Contains(p) && IsLocalPortAvailable(p))
                {
                    _usedPorts.Add(p);
                    _serialToPort[serial] = p;
                    return p;
                }
            }
            throw new InvalidOperationException("No available reverse ports (pool exhausted, max 99 devices).");
        }
    }

    private static bool IsLocalPortAvailable(int port)
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ExclusiveAddressUse = true
            };
            probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private void ReleasePort(string serial)
    {
        lock (_lock)
        {
            if (_serialToPort.Remove(serial, out var port))
                _usedPorts.Remove(port);
        }
    }
}

