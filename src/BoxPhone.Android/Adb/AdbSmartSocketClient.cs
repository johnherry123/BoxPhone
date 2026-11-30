// ===========================================================================
// BoxPhone.Android.Adb — Raw TCP ADB Protocol Client
// 100% raw TCP to 127.0.0.1:5037. NEVER forks adb.exe.
// ADB host protocol spec:
//   https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/main/SERVICES.TXT
// ===========================================================================
namespace BoxPhone.Android.Adb;

/// <summary>
/// Thread-safe ADB client. Each high-level operation opens its own TCP session
/// to the ADB daemon (port 5037) so callers never share a socket handle.
/// No adb.exe is ever spawned.
/// </summary>
public sealed class AdbSmartSocketClient : IAsyncDisposable
{
    private readonly ILogger<AdbSmartSocketClient> _log;
    private readonly string                        _host;
    private readonly int                           _port;

    public AdbSmartSocketClient(ILogger<AdbSmartSocketClient> log,
                                 string host = AdbConstants.AdbServerHost,
                                 int    port = AdbConstants.AdbServerPort)
    {
        _log  = log;
        _host = host;
        _port = port;
    }

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    /// <summary>Returns all serials that are in "device" state right now.</summary>
    public async ValueTask<IReadOnlyList<string>> GetDeviceSerialsAsync(CancellationToken ct)
    {
        await using var s = await OpenSessionAsync(ct);
        string raw = await s.ExecuteHostCommandAsync("host:devices", ct);
        return ParseDeviceList(raw, onlyReady: true);
    }

    /// <summary>Returns full device list including offline/unauthorized lines.</summary>
    public async ValueTask<IReadOnlyList<(string Serial, string State)>> GetDeviceListAsync(
        CancellationToken ct)
    {
        await using var s = await OpenSessionAsync(ct);
        string raw = await s.ExecuteHostCommandAsync("host:devices", ct);
        return ParseDeviceListFull(raw);
    }

    /// <summary>Fast non-retrying TCP probe to check whether the local ADB daemon is listening.</summary>
    public async ValueTask<bool> IsDaemonReachableAsync(int timeoutMs = 250, CancellationToken ct = default)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(timeoutMs);
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            await sock.ConnectAsync(new IPEndPoint(IPAddress.Parse(_host), _port), probeCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Asks the ADB daemon to reset any USB transports stuck in the "offline" state.</summary>
    public async ValueTask ReconnectOfflineAsync(CancellationToken ct = default)
    {
        try
        {
            await using var s = await OpenSessionAsync(ct);
            _ = await s.ExecuteHostCommandAsync("host:reconnect-offline", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug("host:reconnect-offline non-fatal warning: {Msg}", ex.Message);
        }
    }

    /// <summary>Runs an adb shell command and returns all stdout as a string.</summary>
    public async ValueTask<string> ShellCommandAsync(string serial, string command,
                                                      CancellationToken ct)
    {
        string normalizedCommand = NormalizeShellLineEndings(command);
        await using var s = await OpenSessionAsync(ct);
        await s.SwitchTransportAsync(serial, ct);
        return await s.ExecuteShellCommandAsync(normalizedCommand, ct);
    }

    /// <summary>Runs an adb exec: command and returns raw unmangled binary stdout (e.g. screencap -p).</summary>
    public async ValueTask<byte[]> ExecBinaryCommandAsync(string serial, string command,
                                                           CancellationToken ct)
    {
        string normalizedCommand = NormalizeShellLineEndings(command);
        await using var s = await OpenSessionAsync(ct);
        await s.SwitchTransportAsync(serial, ct);
        return await s.ExecuteBinaryCommandAsync(normalizedCommand, ct);
    }

    /// <summary>
    /// Strips Windows CRLF (<c>\r\n</c>) and stray <c>\r</c> from multi-line shell scripts
    /// before sending to Android <c>/system/bin/sh</c> so <c>iptables</c> and shell parsers never fail on <c>\r</c>.
    /// </summary>
    public static string NormalizeShellLineEndings(string command)
    {
        if (string.IsNullOrEmpty(command) || !command.Contains('\r'))
            return command;
        return command.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>Pushes bytes to a remote path via SYNC protocol.</summary>
    public async ValueTask PushFileAsync(string serial, ReadOnlyMemory<byte> data,
                                          string remotePath, int permissions,
                                          CancellationToken ct)
    {
        await using var s = await OpenSessionAsync(ct);
        await s.SwitchTransportAsync(serial, ct);
        await s.SyncPushAsync(data, remotePath, permissions, ct);
    }

    /// <summary>
    /// Establishes: phone:remotePort → PC:localPort reverse tunnel.
    /// Uses ADB "reverse:forward:tcp:R;tcp:L" service.
    /// Returns true on success.
    /// </summary>
    public async ValueTask<bool> SetupReversePortAsync(string serial,
                                                        int remotePort, int localPort,
                                                        CancellationToken ct)
    {
        await using var s = await OpenSessionAsync(ct);
        await s.SwitchTransportAsync(serial, ct);
        // After transport switch, host-local commands use "reverse:" prefix without host: prefix
        string cmd = $"reverse:forward:tcp:{remotePort};tcp:{localPort}";
        try
        {
            await s.ExecuteDeviceCommandAsync(cmd, expectData: false, ct);
            _log.LogInformation("[{Serial}] Reverse port phone:{R} → PC:{L} established.",
                                serial, remotePort, localPort);
            return true;
        }
        catch (AdbException ex)
        {
            _log.LogWarning("[{Serial}] reverse:forward failed: {Msg}", serial, ex.Message);
            return false;
        }
    }

    /// <summary>Removes a specific reverse port mapping.</summary>
    public async ValueTask RemoveReversePortAsync(string serial, int remotePort,
                                                   CancellationToken ct)
    {
        try
        {
            await using var s = await OpenSessionAsync(ct);
            await s.SwitchTransportAsync(serial, ct);
            await s.ExecuteDeviceCommandAsync($"reverse:killforward:tcp:{remotePort}",
                                              expectData: false, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[{Serial}] RemoveReversePort({R}) failed (non-fatal).",
                            serial, remotePort);
        }
    }

    /// <summary>
    /// Lists the device's active reverse mappings (<c>adb reverse --list</c>) as (phonePort, pcPort) pairs.
    /// Used by the reverse-tunnel heartbeat: a cable glitch silently wipes every mapping on adbd.
    /// </summary>
    public async ValueTask<IReadOnlyList<(int PhonePort, int PcPort)>> ListReversePortsAsync(
        string serial, CancellationToken ct)
    {
        await using var s = await OpenSessionAsync(ct);
        await s.SwitchTransportAsync(serial, ct);
        string payload = await s.ExecuteDeviceCommandAsync(
            "reverse:list-forward", expectData: true, ct, requirePayload: true);
        return BoxPhone.Android.Port.ReverseTunnelHealth.ParseReverseList(payload);
    }

    /// <summary>Removes ALL reverse port mappings for a device.</summary>
    public async ValueTask RemoveAllReversePortsAsync(string serial, CancellationToken ct)
    {
        try
        {
            await using var s = await OpenSessionAsync(ct);
            await s.SwitchTransportAsync(serial, ct);
            await s.ExecuteDeviceCommandAsync("reverse:killforward-all",
                                              expectData: false, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[{Serial}] RemoveAllReversePorts failed (non-fatal).", serial);
        }
    }

    /// <summary>
    /// Opens a persistent raw stream to a localabstract socket on the device.
    /// Used to connect to scrcpy-server's listening socket (tunnel_forward=false mode).
    /// Caller owns the returned AdbSession — must dispose it.
    /// </summary>
    public async ValueTask<AdbSession> OpenLocalAbstractSocketAsync(string serial,
                                                                      string socketName,
                                                                      CancellationToken ct)
    {
        var s = await OpenSessionAsync(ct);
        try
        {
            await s.SwitchTransportAsync(serial, ct);
            // Open a raw byte-stream channel to the abstract socket
            await s.OpenRawSocketAsync($"localabstract:{socketName}", ct);
            return s; // Caller takes ownership
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Discovers screen resolution and device model via shell commands.
    /// Returns (width, height, model, androidVersion).
    /// </summary>
    public async ValueTask<(int Width, int Height, string Model, string AndroidVersion)>
        GetDeviceInfoAsync(string serial, CancellationToken ct)
    {
        // Run all queries in one shell invocation with explicit prefixes for deterministic parsing
        string combined = await ShellCommandAsync(
            serial,
            "wm size; echo MODEL:$(getprop ro.product.model); echo REL:$(getprop ro.build.version.release)",
            ct);

        string[] lines = combined.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        int width = 1080, height = 2400;
        string model = "Unknown", androidVer = "10";

        foreach (string line in lines)
        {
            string l = line.Trim();
            if (l.StartsWith("Physical size:", StringComparison.OrdinalIgnoreCase)
                || l.StartsWith("Override size:", StringComparison.OrdinalIgnoreCase))
            {
                int colon = l.IndexOf(':');
                if (colon >= 0)
                {
                    string dims = l[(colon + 1)..].Trim();
                    int x = dims.IndexOf('x');
                    if (x > 0
                        && int.TryParse(dims[..x], out int w)
                        && int.TryParse(dims[(x + 1)..], out int h))
                    {
                        width  = w;
                        height = h;
                    }
                }
            }
            else if (l.StartsWith("MODEL:", StringComparison.Ordinal))
            {
                string val = l["MODEL:".Length..].Trim();
                if (val.Length > 0) model = val;
            }
            else if (l.StartsWith("REL:", StringComparison.Ordinal))
            {
                string val = l["REL:".Length..].Trim();
                if (val.Length > 0) androidVer = val;
            }
        }

        return (width, height, model, androidVer);
    }

    // -------------------------------------------------------------------------
    // Internal
    // -------------------------------------------------------------------------

    internal async ValueTask<AdbSession> OpenSessionAsync(CancellationToken ct)
    {
        for (int attempt = 0; attempt < AdbConstants.ConnectMaxRetries; attempt++)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(_host), _port), ct);
                return new AdbSession(socket);
            }
            catch (SocketException ex) when (attempt < AdbConstants.ConnectMaxRetries - 1
                                              && !ct.IsCancellationRequested)
            {
                socket?.Dispose();
                _log.LogWarning("ADB connect attempt {A}/{Max} failed: {Msg}. Retry in {D}ms...",
                    attempt + 1, AdbConstants.ConnectMaxRetries, ex.Message, AdbConstants.ConnectRetryMs);
                await Task.Delay(AdbConstants.ConnectRetryMs * (attempt + 1), ct); // linear back-off
            }
            catch
            {
                socket?.Dispose();
                throw;
            }
        }

        throw new AdbException(
            $"Cannot connect to ADB daemon at {_host}:{_port} " +
            $"after {AdbConstants.ConnectMaxRetries} attempts. Is 'adb start-server' running?");
    }

    private static IReadOnlyList<string> ParseDeviceList(string raw, bool onlyReady)
    {
        var result = new List<string>();
        foreach (string line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 2) continue;
            string serial = parts[0].Trim();
            string state  = parts[1].Trim();
            if (!onlyReady || state == "device")
                result.Add(serial);
        }
        return result;
    }

    private static IReadOnlyList<(string, string)> ParseDeviceListFull(string raw)
    {
        var result = new List<(string, string)>();
        foreach (string line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\t');
            if (parts.Length >= 2)
                result.Add((parts[0].Trim(), parts[1].Trim()));
        }
        return result;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// =============================================================================
// AdbSession — single TCP connection to the ADB daemon
// =============================================================================

/// <summary>
/// Represents one open TCP connection to the ADB daemon.
/// Must be disposed after use; not thread-safe (single sequential use).
/// </summary>
public sealed class AdbSession : IAsyncDisposable
{
    private readonly Socket        _socket;
    private readonly NetworkStream _stream;
    private bool                   _disposed;

    internal AdbSession(Socket socket)
    {
        _socket = socket;
        _stream = new NetworkStream(socket, ownsSocket: false);
    }

    // ---- Host-protocol commands (text-frame: 4-hex-digit length prefix) -----

    /// <summary>
    /// Sends "LLLLCOMMAND" to ADB daemon, reads OKAY/FAIL, then reads the response body.
    /// Used for host-service commands (before transport switch).
    /// </summary>
    internal async ValueTask<string> ExecuteHostCommandAsync(string command, CancellationToken ct)
    {
        await WriteHostMessageAsync(command, ct);

        string status = await ReadExactStringAsync(4, ct);
        if (status == "FAIL")
        {
            string err = await ReadLengthPrefixedStringAsync(ct);
            throw new AdbException($"ADB FAIL on '{command}': {err}");
        }
        if (status != "OKAY")
            throw new AdbException($"Unexpected ADB status '{status}' for command '{command}'.");

        // One-shot host commands (host:devices, host:version) always follow OKAY
        // with a 4-hex-digit byte length ("0000" when empty) + payload.
        return await ReadLengthPrefixedStringAsync(ct);
    }

    /// <summary>
    /// Sends a device-local command after transport switch (e.g. "reverse:forward:...").
    /// Does NOT use 4-hex prefix — uses the host-on-device framing.
    /// </summary>
    internal async ValueTask<string> ExecuteDeviceCommandAsync(string command,
                                                                bool expectData,
                                                                CancellationToken ct,
                                                                bool requirePayload = false)
    {
        await WriteHostMessageAsync(command, ct);

        string status = await ReadExactStringAsync(4, ct);
        if (status == "FAIL")
        {
            string err = await ReadLengthPrefixedStringAsync(ct);
            throw new AdbException($"ADB device command FAIL '{command}': {err}");
        }
        if (status != "OKAY")
            throw new AdbException($"Unexpected status '{status}' for device command '{command}'.");

        if (!expectData || (!requirePayload && !_stream.DataAvailable))
            return string.Empty;

        return await ReadLengthPrefixedStringAsync(ct);
    }

    /// <summary>Switches this session's transport to a specific device serial.</summary>
    internal async ValueTask SwitchTransportAsync(string serial, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        string cmd = $"host:transport:{serial}";
        await WriteHostMessageAsync(cmd, ct);

        string status = await ReadExactStringAsync(4, ct);
        if (status == "FAIL")
        {
            string err = await TryReadFailureReasonAsync(ct);
            throw new AdbException($"Transport switch to '{serial}' rejected: {err}");
        }
        if (status != "OKAY")
            throw new AdbException($"Transport switch to '{serial}' rejected: status='{status}'.");
    }

    /// <summary>Runs a shell command and drains all stdout until connection closes.</summary>
    internal async ValueTask<string> ExecuteShellCommandAsync(string command, CancellationToken ct)
    {
        string service = $"shell:{AdbSmartSocketClient.NormalizeShellLineEndings(command)}";
        await WriteHostMessageAsync(service, ct);

        string status = await ReadExactStringAsync(4, ct);
        if (status == "FAIL")
        {
            string err = await TryReadFailureReasonAsync(ct);
            throw new AdbException($"Shell command rejected '{command}': {err}");
        }
        if (status != "OKAY")
            throw new AdbException($"Shell command rejected '{command}': status='{status}'.");

        // Drain stdout until remote side closes the connection
        using var ms = new MemoryStream(4096);
        byte[] tmp = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int n;
            while ((n = await _stream.ReadAsync(tmp, ct)) > 0)
                ms.Write(tmp, 0, n);
        }
        catch (IOException) { /* remote closed — normal for shell commands */ }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)
                             .TrimEnd('\r', '\n', '\0');
    }

    /// <summary>Runs shell:&lt;command&gt; and returns raw binary stdout bytes (Android 7+ shell is raw binary when no PTY requested).</summary>
    internal async ValueTask<byte[]> ExecuteBinaryCommandAsync(string command, CancellationToken ct)
    {
        string service = $"shell:{AdbSmartSocketClient.NormalizeShellLineEndings(command)}";
        await WriteHostMessageAsync(service, ct);

        string status = await ReadExactStringAsync(4, ct);
        if (status == "FAIL")
        {
            string err = await TryReadFailureReasonAsync(ct);
            throw new AdbException($"Exec command rejected '{command}': {err}");
        }
        if (status != "OKAY")
            throw new AdbException($"Exec command rejected '{command}': status='{status}'.");

        using var ms = new MemoryStream(65_536);
        byte[] tmp = ArrayPool<byte>.Shared.Rent(16_384);
        try
        {
            int n;
            while ((n = await _stream.ReadAsync(tmp, ct)) > 0)
                ms.Write(tmp, 0, n);
        }
        catch (IOException) { /* remote closed — normal EOF */ }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }

        return ms.ToArray();
    }

    /// <summary>Opens a raw byte-stream channel to a local socket on the device.</summary>
    internal async ValueTask OpenRawSocketAsync(string socketSpec, CancellationToken ct)
    {
        await WriteHostMessageAsync(socketSpec, ct);
        string status = await ReadExactStringAsync(4, ct);
        if (status == "FAIL")
        {
            string err = await TryReadFailureReasonAsync(ct);
            throw new AdbException($"Cannot open raw socket '{socketSpec}': {err}");
        }
        if (status != "OKAY")
            throw new AdbException(
                $"Cannot open raw socket '{socketSpec}': status='{status}'.");
        // After OKAY, the stream IS the byte pipe — caller reads/writes _stream directly.
    }

    // ---- SYNC push (binary protocol) -----------------------------------------

    internal async ValueTask SyncPushAsync(ReadOnlyMemory<byte> fileData,
                                            string remotePath, int permissions,
                                            CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remotePath);

        // 1. Open SYNC service
        await WriteHostMessageAsync("sync:", ct);
        string ok = await ReadExactStringAsync(4, ct);
        if (ok == "FAIL")
            throw new AdbException($"SYNC service open failed: {await TryReadFailureReasonAsync(ct)}");
        if (ok != "OKAY")
            throw new AdbException($"SYNC service open failed (status='{ok}').");

        // 2. SEND request  — opcode(4LE) + pathlen(4LE) + "path,perm"
        string pathAndMode = $"{remotePath},{permissions}";
        byte[] pathBytes   = Encoding.UTF8.GetBytes(pathAndMode);
        if (pathBytes.Length > 1024)
            throw new ArgumentException($"ADB remote path exceeds 1024 bytes: {remotePath}", nameof(remotePath));

        byte[] sendHdr     = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(sendHdr.AsSpan(0), (uint)SyncOpcode.Send);
        BinaryPrimitives.WriteUInt32LittleEndian(sendHdr.AsSpan(4), (uint)pathBytes.Length);
        await _stream.WriteAsync(sendHdr, ct);
        await _stream.WriteAsync(pathBytes, ct);

        // 3. DATA chunks (max 64 KB)
        const int ChunkSize = 65_536;
        int offset = 0;
        byte[] chunkHdr = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(chunkHdr.AsSpan(0), (uint)SyncOpcode.Data);

        while (offset < fileData.Length)
        {
            int chunk = Math.Min(ChunkSize, fileData.Length - offset);
            BinaryPrimitives.WriteUInt32LittleEndian(chunkHdr.AsSpan(4), (uint)chunk);
            await _stream.WriteAsync(chunkHdr, ct);
            await _stream.WriteAsync(fileData.Slice(offset, chunk), ct);
            offset += chunk;
        }

        // 4. DONE — opcode(4LE) + mtime(4LE unix seconds)
        byte[] doneHdr = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(doneHdr.AsSpan(0), (uint)SyncOpcode.Done);
        BinaryPrimitives.WriteUInt32LittleEndian(doneHdr.AsSpan(4),
            (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await _stream.WriteAsync(doneHdr, ct);
        await _stream.FlushAsync(ct);

        // 5. Read OKAY/FAIL response (8 bytes: opcode + length)
        byte[] resp = new byte[8];
        await ReadExactAsync(resp.AsMemory(), ct);
        uint respCode = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(0));
        if (respCode == (uint)SyncOpcode.Fail)
        {
            uint errLen = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(4));
            int boundedLen = (int)Math.Min(errLen, 65_536u);
            if (boundedLen == 0)
                throw new AdbException("SYNC PUSH failed (FAIL with empty reason).");

            byte[] errBuf = new byte[boundedLen];
            await ReadExactAsync(errBuf.AsMemory(), ct);
            throw new AdbException($"SYNC PUSH failed: {Encoding.UTF8.GetString(errBuf)}");
        }
        if (respCode != (uint)SyncOpcode.Okay)
            throw new AdbException($"SYNC PUSH returned unexpected opcode 0x{respCode:X8}.");
    }

    // ---- Raw stream access (for callers that need to drive the socket) ------

    /// <summary>Exposes the underlying NetworkStream for direct reading/writing.</summary>
    public NetworkStream Stream => _stream;

    // ---- Low-level helpers --------------------------------------------------

    private async ValueTask WriteHostMessageAsync(string command, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        // ADB text framing: 4 uppercase hex digits of UTF-8 byte count, then the command.
        byte[] cmdBytes = Encoding.UTF8.GetBytes(command);
        if (cmdBytes.Length > 0xFFFF)
            throw new ArgumentException($"ADB command exceeds 65535 UTF-8 bytes ({cmdBytes.Length} bytes).", nameof(command));

        byte[] frame    = new byte[4 + cmdBytes.Length];
        // Write length as 4-char uppercase hex ASCII
        string hexLen   = cmdBytes.Length.ToString("X4");
        Encoding.ASCII.GetBytes(hexLen, 0, 4, frame, 0);
        cmdBytes.CopyTo(frame, 4);
        await _stream.WriteAsync(frame, ct);
        await _stream.FlushAsync(ct);
    }

    private async ValueTask<string> TryReadFailureReasonAsync(CancellationToken ct)
    {
        try
        {
            return _stream.DataAvailable ? await ReadLengthPrefixedStringAsync(ct) : "status=FAIL";
        }
        catch
        {
            return "status=FAIL";
        }
    }

    private async ValueTask<string> ReadLengthPrefixedStringAsync(CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        await ReadExactAsync(lenBuf.AsMemory(), ct);
        if (!int.TryParse(Encoding.ASCII.GetString(lenBuf), System.Globalization.NumberStyles.HexNumber, null, out int len) ||
            len < 0 || len > 4 * 1024 * 1024)
        {
            throw new AdbException("ADB returned invalid length prefix.");
        }
        if (len == 0) return string.Empty;
        byte[] data = new byte[len];
        await ReadExactAsync(data.AsMemory(), ct);
        return Encoding.UTF8.GetString(data);
    }

    private async ValueTask<string> ReadExactStringAsync(int byteCount, CancellationToken ct)
    {
        byte[] buf = new byte[byteCount];
        await ReadExactAsync(buf.AsMemory(), ct);
        return Encoding.ASCII.GetString(buf);
    }

    internal async ValueTask ReadExactAsync(Memory<byte> buf, CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await _stream.ReadAsync(buf.Slice(read), ct);
            if (n == 0)
                throw new EndOfStreamException(
                    "ADB connection closed while reading (expected more bytes).");
            read += n;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _stream.DisposeAsync(); } catch { /* socket may already be torn down */ }
        try { _socket.Dispose(); } catch { }
    }
}

// =============================================================================
// AdbException
// =============================================================================

/// <summary>Thrown when the ADB protocol returns an error or behaves unexpectedly.</summary>
public sealed class AdbException(string message, Exception? inner = null)
    : Exception(message, inner);
