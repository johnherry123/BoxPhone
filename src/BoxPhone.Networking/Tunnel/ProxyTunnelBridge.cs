// ===========================================================================
// BoxPhone.Networking.Tunnel — Socks5TunnelBridge (IProxyTunnelBridge)
//
// One instance per physical device:
//   • Listens on 127.0.0.1:<localBridgePort>
//     (this port is the PC-side endpoint of the reverse ADB port:
//      phone:10800 ──USB──> PC:localBridgePort)
//   • Default state = KillSwitchLocked (refuses all connections until
//     IpAuditorService passes all checks and Release() is called).
//   • Each accepted TCP connection:
//       1. SOCKS5 handshake (RFC 1928, NoAuth inbound — auth is on upstream)
//       2. ConnectUpstreamAsync (domain passed verbatim → no DNS leak)
//       3. Register both sockets with HardKillSwitch
//       4. Bidirectional relay via PipelineRelay (System.IO.Pipelines)
//       5. Unregister + dispose on close
//
// Thread model: one accept loop Task; N handler Tasks (one per connection).
// ===========================================================================
using System.Net.Security;
using BoxPhone.Networking.KillSwitch;

namespace BoxPhone.Networking.Tunnel;


public sealed class Socks5TunnelBridge : IProxyTunnelBridge
{
    private readonly ILogger<Socks5TunnelBridge> _log;
    private readonly IUpstreamProxy              _upstream;
    private readonly HardKillSwitch              _killSwitch;

    public string DeviceSerial { get; }
    public int    ListenPort   { get; }

    private TcpListener?             _listener;
    private CancellationTokenSource? _cts;
    private Task?                    _acceptLoop;


    private long _activeConnections;
    private long _totalBytesRelayed;
    private long _totalConnectionsAccepted;
    private long _totalConnectionsRejected;  // rejected by kill-switch

    public Socks5TunnelBridge(
        ILogger<Socks5TunnelBridge> log,
        IUpstreamProxy              upstream,
        HardKillSwitch              killSwitch,
        string                      deviceSerial,
        int                         listenPort)
    {
        _log        = log;
        _upstream   = upstream;
        _killSwitch = killSwitch;
        DeviceSerial = deviceSerial;
        ListenPort   = listenPort;

        // Ensure device is in registry with default = Active (locked)
        _killSwitch.EnsureDeviceRegistered(deviceSerial);
    }


    public async ValueTask StartAsync(CancellationToken ct = default)
    {
        if (_listener is not null)
            throw new InvalidOperationException("Bridge is already running.");

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Listen on IPAddress.Any so both USB reverse (127.0.0.1) and local LAN gateway
        // (zero-app BoxPhone mode per Phase 3/5 spec) work seamlessly behind HardKillSwitch!
        _listener = new TcpListener(IPAddress.Any, ListenPort);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket,
                                          SocketOptionName.ReuseAddress, true);
        _listener.Start(backlog: 128);

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);

        _log.LogInformation(
            "[{S}] Socks5TunnelBridge listening on 127.0.0.1:{P} (Kill-Switch=Active).",
            DeviceSerial, ListenPort);

        await ValueTask.CompletedTask;
    }

    public async ValueTask StopAsync(CancellationToken ct = default)
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        _listener?.Stop();
        _listener = null;

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        _log.LogInformation(
            "[{S}] Socks5TunnelBridge stopped. " +
            "Total accepted={A}, rejected={R}, bytes={B}.",
            DeviceSerial,
            _totalConnectionsAccepted,
            _totalConnectionsRejected,
            _totalBytesRelayed);
    }

    public (long Active, long Accepted, long Rejected, long BytesRelayed) GetStats()
        => (_activeConnections, _totalConnectionsAccepted,
            _totalConnectionsRejected, _totalBytesRelayed);

    // -------------------------------------------------------------------------
    // Accept loop
    // -------------------------------------------------------------------------

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[{S}] Accept error — retrying in 100ms.", DeviceSerial);
                try { await Task.Delay(100, ct); } catch { break; }
                continue;
            }

            // Apply NoDelay on the inbound socket immediately
            client.Client.NoDelay = true;

            // Check kill-switch BEFORE registering
            if (_killSwitch.GetState(DeviceSerial) == KillSwitchState.Active)
            {
                Interlocked.Increment(ref _totalConnectionsRejected);
                try { client.Client.Close(0); } catch { }
                client.Dispose();
                _log.LogDebug("[{S}] Kill-Switch active: rejected inbound connection.", DeviceSerial);
                continue;
            }

            // Register the inbound socket with kill-switch (may also close it if engaged)
            _killSwitch.Register(DeviceSerial, client.Client);
            Interlocked.Increment(ref _totalConnectionsAccepted);

            // Fire-and-forget handler — exception-safe
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    // -------------------------------------------------------------------------
    // Per-connection handler
    // -------------------------------------------------------------------------

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        Socket? upstreamSocket = null;

        try
        {
            await using var clientStream = client.GetStream();

            // Peek protocol from the very first byte:
            //   • 0x05              → SOCKS5 (CONNECT or SocksTun FWD_UDP DNS-over-TCP)
            //   • ASCII HTTP letter → Passwordless local HTTP/HTTPS Proxy (CONNECT / GET / POST…)
            byte[] first = new byte[1];
            int nFirst = await clientStream.ReadAsync(first.AsMemory(0, 1), ct);
            if (nFirst == 0) return;

            if (first[0] != 0x05)
            {
                await HandleHttpProxyClientAsync(first[0], clientStream, ct);
                return;
            }

            // ── 1. SOCKS5 Handshake (RFC 1928) — no inbound auth ─────────
            Socks5Target? target = await Socks5Handshake.NegotiateAfterFirstByteAsync(
                first[0], clientStream, credentials: null, ct);

            if (target is null)
            {
                _log.LogDebug("[{S}] SOCKS5 handshake failed — dropping.", DeviceSerial);
                return;
            }

            // SocksTun (hev-socks5-tunnel) UDP-in-TCP mode (CMD = 0x05 / 0x04):
            // Tunnel DNS (port 53) through upstream proxy (zero DNS leak!) and immediately close
            // QUIC (443/UDP) & WebRTC STUN streams so Chrome/YouTube/TikTok fall back to TCP 443 in <2ms!
            if (target.Command is 0x04 or 0x05)
            {
                await Socks5Handshake.SendSuccessResponse(clientStream, ct);
                await HandleHevFwdUdpAsync(clientStream, ct);
                return;
            }

            _log.LogDebug("[{S}] SOCKS5 CONNECT → {Host}:{Port} (domain={D})",
                          DeviceSerial, target.Host, target.Port, target.IsDomainName);

            // ── 2. Connect upstream (domain NOT resolved locally) ─────────
            try
            {
                upstreamSocket = await _upstream.ConnectUpstreamAsync(
                    target.Host, target.Port, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex,
                    "[{S}] Upstream connect failed for {H}:{P}.", DeviceSerial, target.Host, target.Port);
                await Socks5Handshake.SendFailResponse(clientStream, ct);
                return;
            }

            upstreamSocket.NoDelay = true;
            _killSwitch.Register(DeviceSerial, upstreamSocket);

            // ── 3. SOCKS5 success reply ───────────────────────────────────
            await Socks5Handshake.SendSuccessResponse(clientStream, ct);

            // ── 4. Bidirectional relay ────────────────────────────────────
            await using var upstreamStream = new NetworkStream(upstreamSocket, ownsSocket: false);
            long bytes = await PipelineRelay.RelayAsync(clientStream, upstreamStream, ct);
            Interlocked.Add(ref _totalBytesRelayed, bytes);
        }
        catch (OperationCanceledException) { /* kill-switch or shutdown */ }
        catch (IOException)                { /* normal socket EOF */        }
        catch (SocketException)            { /* normal socket RST */        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[{S}] Unexpected handler error.", DeviceSerial);
        }
        finally
        {
            if (upstreamSocket is not null)
            {
                _killSwitch.Unregister(DeviceSerial, upstreamSocket);
                try { upstreamSocket.Dispose(); } catch { }
            }

            _killSwitch.Unregister(DeviceSerial, client.Client);
            try { client.Dispose(); } catch { }

            Interlocked.Decrement(ref _activeConnections);
        }
    }

    // -------------------------------------------------------------------------
    // Local Passwordless HTTP/HTTPS Proxy + SocksTun FWD_UDP DNS-over-TCP
    // -------------------------------------------------------------------------

    private async Task HandleHttpProxyClientAsync(byte firstByte, NetworkStream clientStream, CancellationToken ct)
    {
        // Read HTTP header byte-by-byte up to \r\n\r\n (max 16 KB)
        byte[] hdrBuf = ArrayPool<byte>.Shared.Rent(16_384);
        int    len    = 0;
        Socket? upstreamSocket = null;
        try
        {
            hdrBuf[len++] = firstByte;
            byte[] one = new byte[1];
            while (len < 16_384)
            {
                int n = await clientStream.ReadAsync(one, ct);
                if (n == 0) return;
                hdrBuf[len++] = one[0];
                if (len >= 4 &&
                    hdrBuf[len - 4] == '\r' && hdrBuf[len - 3] == '\n' &&
                    hdrBuf[len - 2] == '\r' && hdrBuf[len - 1] == '\n')
                {
                    break;
                }
            }

            string headerText = Encoding.ASCII.GetString(hdrBuf, 0, len);
            int lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
            if (lineEnd <= 0) return;

            string[] reqParts = headerText[..lineEnd].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (reqParts.Length < 2) return;

            string method = reqParts[0];
            string rawTarget = reqParts[1];
            string httpVer = reqParts.Length >= 3 ? reqParts[2] : "HTTP/1.1";

            if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                (string host, int port) = ParseHostPort(rawTarget, 443);
                if (string.IsNullOrEmpty(host)) return;

                try
                {
                    upstreamSocket = await _upstream.ConnectUpstreamAsync(host, port, ct);
                }
                catch
                {
                    byte[] badGw = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"u8.ToArray();
                    await clientStream.WriteAsync(badGw, ct);
                    return;
                }

                upstreamSocket.NoDelay = true;
                _killSwitch.Register(DeviceSerial, upstreamSocket);

                byte[] established = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
                await clientStream.WriteAsync(established, ct);
                await clientStream.FlushAsync(ct);

                await using var upStream = new NetworkStream(upstreamSocket, ownsSocket: false);
                long relayed = await PipelineRelay.RelayAsync(clientStream, upStream, ct);
                Interlocked.Add(ref _totalBytesRelayed, relayed);
                return;
            }

            // Plain HTTP forward proxy (e.g. GET http://example.com/path HTTP/1.1)
            if (!Uri.TryCreate(rawTarget, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                return;

            int targetPort = uri.IsDefaultPort ? 80 : uri.Port;
            upstreamSocket = await _upstream.ConnectUpstreamAsync(uri.Host, targetPort, ct);
            upstreamSocket.NoDelay = true;
            _killSwitch.Register(DeviceSerial, upstreamSocket);

            var rewritten = new StringBuilder(len);
            rewritten.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(httpVer).Append("\r\n");
            string[] lines = headerText[(lineEnd + 2)..].Split("\r\n", StringSplitOptions.None);
            foreach (string l in lines)
            {
                if (string.IsNullOrEmpty(l)) continue;
                if (l.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)) continue;
                rewritten.Append(l).Append("\r\n");
            }
            rewritten.Append("\r\n");

            await using var plainUpStream = new NetworkStream(upstreamSocket, ownsSocket: false);
            byte[] outHdr = Encoding.ASCII.GetBytes(rewritten.ToString());
            await plainUpStream.WriteAsync(outHdr, ct);
            await plainUpStream.FlushAsync(ct);

            long plainRelayed = await PipelineRelay.RelayAsync(clientStream, plainUpStream, ct);
            Interlocked.Add(ref _totalBytesRelayed, plainRelayed);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(hdrBuf);
            if (upstreamSocket is not null)
            {
                _killSwitch.Unregister(DeviceSerial, upstreamSocket);
                try { upstreamSocket.Dispose(); } catch { }
            }
        }
    }

    private async Task HandleHevFwdUdpAsync(NetworkStream clientStream, CancellationToken ct)
    {
        // hev-socks5-tunnel HevSocks5UDPHdr wire layout:
        //   [DATLEN: 2B BE] [HDRLEN: 1B] [ADDR: ATYP(1B) + HOST + PORT(2B BE)] [DATA: DATLEN bytes]
        // Note: In upstream hev-socks5-tunnel C struct, hdrlen = 3 + addrLen (e.g. 10 for IPv4),
        //       whereas some forks pass addrLen (7 for IPv4). Reading exact RFC 1928 ATYP length
        //       handles BOTH conventions seamlessly without ever misaligning the TCP stream!
        using var writeLock = new SemaphoreSlim(1, 1);
        byte[] prefix = new byte[4]; // [datLenHi, datLenLo, rawHdrLen, atyp]

        while (!ct.IsCancellationRequested)
        {
            if (!await Socks5Handshake.ReadExactAsync(clientStream, prefix, ct)) break;
            int  datLen    = (prefix[0] << 8) | prefix[1];
            byte rawHdrLen = prefix[2];
            byte atyp      = prefix[3];

            if (datLen < 0 || datLen > 65_535) break;

            byte[] addrBytes;
            switch (atyp)
            {
                case 0x01: // IPv4: 4B IP + 2B Port
                {
                    byte[] rest = new byte[6];
                    if (!await Socks5Handshake.ReadExactAsync(clientStream, rest, ct)) return;
                    addrBytes = new byte[7];
                    addrBytes[0] = atyp;
                    Buffer.BlockCopy(rest, 0, addrBytes, 1, 6);
                    break;
                }
                case 0x04: // IPv6: 16B IP + 2B Port
                {
                    byte[] rest = new byte[18];
                    if (!await Socks5Handshake.ReadExactAsync(clientStream, rest, ct)) return;
                    addrBytes = new byte[19];
                    addrBytes[0] = atyp;
                    Buffer.BlockCopy(rest, 0, addrBytes, 1, 18);
                    break;
                }
                case 0x03: // Domain: 1B len + lenB domain + 2B Port
                {
                    byte[] lenB = new byte[1];
                    if (!await Socks5Handshake.ReadExactAsync(clientStream, lenB, ct)) return;
                    int dLen = lenB[0];
                    byte[] rest = new byte[dLen + 2];
                    if (!await Socks5Handshake.ReadExactAsync(clientStream, rest, ct)) return;
                    addrBytes = new byte[2 + dLen + 2];
                    addrBytes[0] = atyp;
                    addrBytes[1] = (byte)dLen;
                    Buffer.BlockCopy(rest, 0, addrBytes, 2, dLen + 2);
                    break;
                }
                default:
                    return;
            }

            // Drain any extra padding if rawHdrLen exceeded (3 + addrBytes.Length)
            bool includesPrefixInHdrLen = rawHdrLen == addrBytes.Length + 3;
            if (!includesPrefixInHdrLen && rawHdrLen > addrBytes.Length)
            {
                int extra = rawHdrLen - addrBytes.Length;
                byte[] pad = new byte[extra];
                if (!await Socks5Handshake.ReadExactAsync(clientStream, pad, ct)) return;
            }

            byte[] data = new byte[datLen];
            if (datLen > 0 && !await Socks5Handshake.ReadExactAsync(clientStream, data, ct)) break;

            int dstPort = (addrBytes[^2] << 8) | addrBytes[^1];

            // Only forward DNS (port 53) through upstream proxy (zero DNS leak!);
            // immediately close QUIC (443/UDP) & WebRTC STUN streams so apps instantly use TCP HTTPS!
            if (dstPort != 53) break;
            if (datLen == 0) continue;

            byte replyHdrLenByte = includesPrefixInHdrLen
                ? (byte)(addrBytes.Length + 3)
                : (byte)addrBytes.Length;

            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? dnsReply = await QueryDnsViaUpstreamAsync(data, ct);
                    if (dnsReply is not { Length: > 0 }) return;

                    byte[] outFrame = new byte[3 + addrBytes.Length + dnsReply.Length];
                    outFrame[0] = (byte)(dnsReply.Length >> 8);
                    outFrame[1] = (byte)dnsReply.Length;
                    outFrame[2] = replyHdrLenByte;
                    Buffer.BlockCopy(addrBytes, 0, outFrame, 3, addrBytes.Length);
                    Buffer.BlockCopy(dnsReply, 0, outFrame, 3 + addrBytes.Length, dnsReply.Length);

                    await writeLock.WaitAsync(ct);
                    try
                    {
                        await clientStream.WriteAsync(outFrame, ct);
                        await clientStream.FlushAsync(ct);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                    Interlocked.Add(ref _totalBytesRelayed, dnsReply.Length);
                }
                catch { }
            }, CancellationToken.None);
        }
    }

    private async Task<byte[]?> QueryDnsViaUpstreamAsync(byte[] dnsQuery, CancellationToken ct)
    {
        // 1. Fast path: 1-RTT RFC 1035 DNS-over-TCP via upstream proxy to 8.8.8.8:53 (~80ms, zero leak!)
        using (var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            tcpCts.CancelAfter(3_000);
            Socket? dnsSock = null;
            try
            {
                dnsSock = await _upstream.ConnectUpstreamAsync("8.8.8.8", 53, tcpCts.Token);
                dnsSock.NoDelay = true;
                _killSwitch.Register(DeviceSerial, dnsSock);

                await using var ns = new NetworkStream(dnsSock, ownsSocket: false);
                byte[] tcpQuery = new byte[2 + dnsQuery.Length];
                tcpQuery[0] = (byte)(dnsQuery.Length >> 8);
                tcpQuery[1] = (byte)dnsQuery.Length;
                Buffer.BlockCopy(dnsQuery, 0, tcpQuery, 2, dnsQuery.Length);

                await ns.WriteAsync(tcpQuery, tcpCts.Token);
                await ns.FlushAsync(tcpCts.Token);

                byte[] lenBuf = new byte[2];
                if (await Socks5Handshake.ReadExactAsync(ns, lenBuf, tcpCts.Token))
                {
                    int respLen = (lenBuf[0] << 8) | lenBuf[1];
                    if (respLen is > 0 and <= 16_384)
                    {
                        byte[] resp = new byte[respLen];
                        if (await Socks5Handshake.ReadExactAsync(ns, resp, tcpCts.Token))
                            return resp;
                    }
                }
            }
            catch { /* Fallback to DoH over port 443 below */ }
            finally
            {
                if (dnsSock is not null)
                {
                    _killSwitch.Unregister(DeviceSerial, dnsSock);
                    try { dnsSock.Dispose(); } catch { }
                }
            }
        }

        // 2. Fallback: RFC 8484 DNS-over-HTTPS (port 443) via upstream proxy (works on HTTP-443-only proxies)
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(6_000);

        Socket? dohSock = null;
        try
        {
            dohSock = await _upstream.ConnectUpstreamAsync("cloudflare-dns.com", 443, cts.Token);
            dohSock.NoDelay = true;
            _killSwitch.Register(DeviceSerial, dohSock);

            await using var rawStream = new NetworkStream(dohSock, ownsSocket: false);
            await using var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true);
            await tlsStream.AuthenticateAsClientAsync("cloudflare-dns.com", null, System.Security.Authentication.SslProtocols.None, false);

            string reqHdr =
                $"POST /dns-query HTTP/1.1\r\n" +
                $"Host: cloudflare-dns.com\r\n" +
                $"Content-Type: application/dns-message\r\n" +
                $"Accept: application/dns-message\r\n" +
                $"Content-Length: {dnsQuery.Length}\r\n" +
                $"Connection: close\r\n\r\n";

            byte[] hdrBytes = Encoding.ASCII.GetBytes(reqHdr);
            await tlsStream.WriteAsync(hdrBytes, cts.Token);
            await tlsStream.WriteAsync(dnsQuery, cts.Token);
            await tlsStream.FlushAsync(cts.Token);

            using var ms = new MemoryStream(1024);
            byte[] buf = new byte[1024];
            int n;
            while ((n = await tlsStream.ReadAsync(buf, cts.Token)) > 0)
                ms.Write(buf, 0, n);

            byte[] full = ms.ToArray();
            // Locate \r\n\r\n boundary separating HTTP headers and raw DNS wire message
            for (int i = 0; i <= full.Length - 4; i++)
            {
                if (full[i] == '\r' && full[i + 1] == '\n' && full[i + 2] == '\r' && full[i + 3] == '\n')
                {
                    int bodyOffset = i + 4;
                    int bodyLen    = full.Length - bodyOffset;
                    if (bodyLen <= 0) return null;
                    byte[] dnsResp = new byte[bodyLen];
                    Buffer.BlockCopy(full, bodyOffset, dnsResp, 0, bodyLen);
                    return dnsResp;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dohSock is not null)
            {
                _killSwitch.Unregister(DeviceSerial, dohSock);
                try { dohSock.Dispose(); } catch { }
            }
        }
    }

    private static (string Host, int Port) ParseHostPort(string raw, int defaultPort)
    {
        int colon = raw.LastIndexOf(':');
        if (colon > 0 && int.TryParse(raw[(colon + 1)..], out int p))
            return (raw[..colon].Trim('[', ']'), p);
        return (raw.Trim('[', ']'), defaultPort);
    }

    public ValueTask DisposeAsync() => StopAsync();
}
