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
using System.Threading.Channels;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;

namespace BoxPhone.Networking.Tunnel;


public sealed class Socks5TunnelBridge : IProxyTunnelBridge
{
    private const int SocketBufferBytes = 262_144; // 256 KB send/recv buffers for fast APK downloads
    private const int MaxConcurrentConnections = 512;
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DnsCacheTtl            = TimeSpan.FromMinutes(5);

    private readonly ILogger<Socks5TunnelBridge> _log;
    private readonly IUpstreamProxy              _upstream;
    private readonly HardKillSwitch              _killSwitch;
    private readonly SocketsHttpHandler          _dohHandler;
    private readonly HttpClient                  _dohClient;

    private readonly ConcurrentDictionary<string, (byte[] Payload, DateTimeOffset ExpiresUtc)> _dnsCache
        = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflightDns
        = new(StringComparer.Ordinal);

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
        _log         = log;
        _upstream    = upstream;
        _killSwitch  = killSwitch;
        DeviceSerial = deviceSerial;
        ListenPort   = listenPort;

        // Ensure device is in registry with default = Active (locked)
        _killSwitch.EnsureDeviceRegistered(deviceSerial);

        // Persistent Keep-Alive HTTP/2 DoH client strictly bound to this device's upstream proxy + HardKillSwitch
        _dohHandler = new SocketsHttpHandler
        {
            UseProxy                        = false,
            AllowAutoRedirect               = false,
            AutomaticDecompression          = DecompressionMethods.None,
            PooledConnectionLifetime        = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout     = TimeSpan.FromSeconds(45),
            MaxConnectionsPerServer         = 8,
            EnableMultipleHttp2Connections  = true,
            ConnectTimeout                  = TimeSpan.FromSeconds(8),
            ConnectCallback = async (ctx, token) =>
            {
                if (_killSwitch.GetState(DeviceSerial) == KillSwitchState.Active)
                    throw new SocketException((int)SocketError.NetworkUnreachable, "HardKillSwitch is Active.");

                EnsureUpstreamAdapterHealthyOrEngageKillSwitch();
                var sock = await ConnectUpstreamWithFailClosedGuardAsync(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, token);
                try
                {
                    ConfigureHighThroughputSocket(sock);
                    _killSwitch.Register(DeviceSerial, sock);
                    if (_killSwitch.GetState(DeviceSerial) == KillSwitchState.Active)
                        throw new SocketException((int)SocketError.NetworkUnreachable, "HardKillSwitch is Active.");
                    return new KillSwitchTrackedStream(sock, _killSwitch, DeviceSerial);
                }
                catch
                {
                    _killSwitch.Unregister(DeviceSerial, sock);
                    try { sock.Dispose(); } catch { }
                    throw;
                }
            }
        };

        _dohClient = new HttpClient(_dohHandler, disposeHandler: false)
        {
            Timeout               = TimeSpan.FromSeconds(6),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy  = HttpVersionPolicy.RequestVersionOrLower
        };
    }


    public async ValueTask StartAsync(CancellationToken ct = default)
    {
        if (_listener is not null)
            throw new InvalidOperationException("Bridge is already running.");

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Strictly bind 127.0.0.1 so local passwordless USB reverse ports are never exposed on LAN/WAN!
        _listener = new TcpListener(IPAddress.Loopback, ListenPort);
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
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null) return;
        await cts.CancelAsync();
        _listener?.Stop();
        _listener = null;

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cts.Dispose();

        _dnsCache.Clear();
        _inflightDns.Clear();
        try { _dohClient.Dispose(); } catch { }
        try { _dohHandler.Dispose(); } catch { }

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

            // Apply NoDelay + 256 KB buffers on the inbound USB reverse socket immediately
            ConfigureHighThroughputSocket(client.Client);

            // Check kill-switch BEFORE registering
            if (_killSwitch.GetState(DeviceSerial) == KillSwitchState.Active)
            {
                _dnsCache.Clear();
                Interlocked.Increment(ref _totalConnectionsRejected);
                try { client.Client.Close(0); } catch { }
                client.Dispose();
                _log.LogDebug("[{S}] Kill-Switch active: rejected inbound connection.", DeviceSerial);
                continue;
            }

            // Reject excess concurrent connections cleanly so runaway clients cannot exhaust sockets
            if (Interlocked.Read(ref _activeConnections) >= MaxConcurrentConnections)
            {
                try { client.Client.Close(0); } catch { }
                client.Dispose();
                continue;
            }

            // Register the inbound socket atomically with kill-switch
            if (!_killSwitch.TryRegister(DeviceSerial, client.Client))
            {
                _dnsCache.Clear();
                Interlocked.Increment(ref _totalConnectionsRejected);
                client.Dispose();
                continue;
            }
            Interlocked.Increment(ref _totalConnectionsAccepted);

            // Linked to bridge lifetime cancellation token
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

            // sing-box SagerNet UDP-over-TCP (UoT v1/v2) or RFC 1035 DNS-over-TCP (port 53):
            // Intercept port 53 TCP DNS streams (e.g. sing-box `tcp://8.8.8.8:53` detour `socks-out`)
            // so DNS always succeeds even when upstream is ExternalHttpProxy or blocks raw port 53!
            if (target.Port == 53)
            {
                EnsureUpstreamAdapterHealthyOrEngageKillSwitch();
                await Socks5Handshake.SendSuccessResponse(clientStream, ct);
                await HandleTcpDnsStreamAsync(clientStream, ct);
                return;
            }

            _log.LogDebug("[{S}] SOCKS5 CONNECT → {Host}:{Port} (domain={D})",
                          DeviceSerial, target.Host, target.Port, target.IsDomainName);

            // Fast-fail stale hev-socks5-tunnel MapDns bogon IPs (240.0.0.0/4) in 0ms so apps immediately re-resolve DNS
            // instead of waiting 15s for the upstream SOCKS5 proxy to time out on an unroutable Class-E address.
            if (target.Host.StartsWith("240.", StringComparison.Ordinal))
            {
                await Socks5Handshake.SendFailResponse(clientStream, ct);
                return;
            }

            // ── 2. Connect upstream (domain NOT resolved locally) ─────────
            try
            {
                EnsureUpstreamAdapterHealthyOrEngageKillSwitch();
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(UpstreamConnectTimeout);
                upstreamSocket = await ConnectUpstreamWithFailClosedGuardAsync(
                    target.Host, target.Port, connectCts.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogDebug(ex,
                    "[{S}] Upstream connect failed for {H}:{P}.", DeviceSerial, target.Host, target.Port);
                await Socks5Handshake.SendFailResponse(clientStream, ct);
                return;
            }

            ConfigureHighThroughputSocket(upstreamSocket);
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
            bool foundEnd = false;
            while (len < 16_384)
            {
                int n = await clientStream.ReadAsync(one, ct);
                if (n == 0) return;
                hdrBuf[len++] = one[0];
                if (len >= 4 &&
                    hdrBuf[len - 4] == '\r' && hdrBuf[len - 3] == '\n' &&
                    hdrBuf[len - 2] == '\r' && hdrBuf[len - 1] == '\n')
                {
                    foundEnd = true;
                    break;
                }
            }

            if (!foundEnd)
            {
                byte[] tooLarge = "HTTP/1.1 431 Request Header Fields Too Large\r\nConnection: close\r\n\r\n"u8.ToArray();
                try { await clientStream.WriteAsync(tooLarge, ct); } catch { }
                return;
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
                    EnsureUpstreamAdapterHealthyOrEngageKillSwitch();
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(UpstreamConnectTimeout);
                    upstreamSocket = await ConnectUpstreamWithFailClosedGuardAsync(host, port, connectCts.Token);
                }
                catch when (!ct.IsCancellationRequested)
                {
                    byte[] badGw = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"u8.ToArray();
                    await clientStream.WriteAsync(badGw, ct);
                    return;
                }

                ConfigureHighThroughputSocket(upstreamSocket);
                if (!_killSwitch.TryRegister(DeviceSerial, upstreamSocket))
                    return;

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
            EnsureUpstreamAdapterHealthyOrEngageKillSwitch();
            using (var plainConnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                plainConnectCts.CancelAfter(UpstreamConnectTimeout);
                upstreamSocket = await ConnectUpstreamWithFailClosedGuardAsync(uri.Host, targetPort, plainConnectCts.Token);
            }
            ConfigureHighThroughputSocket(upstreamSocket);
            if (!_killSwitch.TryRegister(DeviceSerial, upstreamSocket))
                return;

            var rewritten = new StringBuilder(len + 32);
            rewritten.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(httpVer).Append("\r\n");
            string[] lines = headerText[(lineEnd + 2)..].Split("\r\n", StringSplitOptions.None);
            foreach (string l in lines)
            {
                if (string.IsNullOrEmpty(l)) continue;
                if (l.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)) continue;
                if (l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                rewritten.Append(l).Append("\r\n");
            }
            rewritten.Append("Connection: close\r\n\r\n");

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

    private async Task HandleTcpDnsStreamAsync(NetworkStream clientStream, CancellationToken ct)
    {
        // RFC 1035 Section 4.2.2 DNS-over-TCP framing: [2-byte big-endian length][DNS message]
        byte[] lenPrefix = new byte[2];
        while (!ct.IsCancellationRequested)
        {
            if (!await Socks5Handshake.ReadExactAsync(clientStream, lenPrefix, ct))
                break;

            int queryLen = (lenPrefix[0] << 8) | lenPrefix[1];
            if (queryLen is <= 0 or > 16_384)
                break;

            byte[] query = new byte[queryLen];
            if (!await Socks5Handshake.ReadExactAsync(clientStream, query, ct))
                break;

            byte[]? dnsReply = await ResolveDnsPacketAsync(query, ct);
            if (dnsReply is not { Length: > 0 })
                break;

            byte[] outFrame = new byte[2 + dnsReply.Length];
            outFrame[0] = (byte)(dnsReply.Length >> 8);
            outFrame[1] = (byte)dnsReply.Length;
            Buffer.BlockCopy(dnsReply, 0, outFrame, 2, dnsReply.Length);

            await clientStream.WriteAsync(outFrame, ct);
            await clientStream.FlushAsync(ct);
            Interlocked.Add(ref _totalBytesRelayed, dnsReply.Length);
        }
    }

    private async Task HandleHevFwdUdpAsync(NetworkStream clientStream, CancellationToken ct)
    {
        // hev-socks5-tunnel HevSocks5UDPHdr wire layout:
        //   [DATLEN: 2B BE] [HDRLEN: 1B] [ADDR: ATYP(1B) + HOST + PORT(2B BE)] [DATA: DATLEN bytes]
        // Bounded reply channel + dedicated writer task ensures zero SemaphoreSlim leak or interleaved writes.
        var replyChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (byte[] outFrame in replyChannel.Reader.ReadAllAsync(sessionCts.Token))
                {
                    await clientStream.WriteAsync(outFrame, sessionCts.Token);
                    await clientStream.FlushAsync(sessionCts.Token);
                }
            }
            catch { }
        }, CancellationToken.None);

        byte[] prefix = new byte[4]; // [datLenHi, datLenLo, rawHdrLen, atyp]

        try
        {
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

                // CRITICAL: NEVER `break` out of the multiplexed hev-socks5-tunnel FWD_UDP session on non-53 packets!
                // Simply discard QUIC (443/UDP), STUN, and NTP datagrams while keeping the DNS FWD_UDP stream alive!
                if (dstPort != 53 || datLen == 0) continue;

                byte replyHdrLenByte = includesPrefixInHdrLen
                    ? (byte)(addrBytes.Length + 3)
                    : (byte)addrBytes.Length;

                var sesTok = sessionCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        byte[]? dnsReply = await ResolveDnsPacketAsync(data, sesTok);
                        if (dnsReply is not { Length: > 0 }) return;

                        byte[] outFrame = new byte[3 + addrBytes.Length + dnsReply.Length];
                        outFrame[0] = (byte)(dnsReply.Length >> 8);
                        outFrame[1] = (byte)dnsReply.Length;
                        outFrame[2] = replyHdrLenByte;
                        Buffer.BlockCopy(addrBytes, 0, outFrame, 3, addrBytes.Length);
                        Buffer.BlockCopy(dnsReply, 0, outFrame, 3 + addrBytes.Length, dnsReply.Length);

                        if (replyChannel.Writer.TryWrite(outFrame))
                            Interlocked.Add(ref _totalBytesRelayed, dnsReply.Length);
                    }
                    catch { }
                }, CancellationToken.None);
            }
        }
        finally
        {
            replyChannel.Writer.TryComplete();
            await sessionCts.CancelAsync();
            try { await writerTask; } catch { }
        }
    }

    private async Task<byte[]?> ResolveDnsPacketAsync(byte[] dnsQuery, CancellationToken ct)
    {
        if (_killSwitch.GetState(DeviceSerial) == KillSwitchState.Active)
        {
            _dnsCache.Clear();
            return null;
        }

        if (_upstream is PcVpnAdapterUpstream vpnUp && !vpnUp.IsAdapterHealthy())
        {
            _dnsCache.Clear();
            _killSwitch.Engage(DeviceSerial, KillReason.ProxyDisconnected);
            _log.LogWarning("[{S}] PC VPN adapter is DOWN during DNS resolution — Kill-Switch ENGAGED (Fail-Closed).", DeviceSerial);
            return null;
        }

        if (TryParseDnsQuestion(dnsQuery, out string qnameLower, out ushort qtype, out ushort qclass, out int questionEnd))
        {
            // Synthesize immediate NOERROR (0 answers) for:
            //   • AAAA (28): USB tunnel is IPv4-only; prevents Happy-Eyeballs IPv6 timeouts.
            //   • SVCB (64) & HTTPS (65): prevents `alpn="h3"` QUIC discovery so Chrome, WebView,
            //     Cronet & Google Play Store connect immediately over fast TCP TLS (HTTP/2) with 0ms QUIC stall!
            if (qclass == 1 && qtype is 28 or 64 or 65)
                return BuildEmptyNoErrorDnsReply(dnsQuery, questionEnd);

            string cacheKey = $"{qtype}:{qnameLower}";
            var now = DateTimeOffset.UtcNow;

            if (_dnsCache.TryGetValue(cacheKey, out var hit))
            {
                if (now < hit.ExpiresUtc && hit.Payload.Length >= 12)
                    return CloneDnsReplyWithTransactionId(hit.Payload, dnsQuery[0], dnsQuery[1]);

                _dnsCache.TryRemove(cacheKey, out _);
            }

            // Coalesce simultaneous identical DNS lookups from Android netd / Play Store.
            // Use bridge lifetime token + bounded timeout so one caller disconnecting doesn't abort shared resolution.
            CancellationToken bridgeCt = _cts?.Token ?? ct;
            Task<byte[]?> sharedTask = _inflightDns.GetOrAdd(
                cacheKey,
                _ => QueryAndCacheUpstreamDnsIsolatedAsync(cacheKey, dnsQuery, bridgeCt));

            byte[]? templateReply = await sharedTask.WaitAsync(ct);

            return templateReply is { Length: >= 12 }
                ? CloneDnsReplyWithTransactionId(templateReply, dnsQuery[0], dnsQuery[1])
                : templateReply;
        }

        return await QueryDnsViaUpstreamAsync(dnsQuery, ct);
    }

    private async Task<byte[]?> QueryAndCacheUpstreamDnsIsolatedAsync(string cacheKey, byte[] dnsQuery, CancellationToken bridgeCt)
    {
        try
        {
            using var dnsTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(bridgeCt);
            dnsTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            return await QueryAndCacheUpstreamDnsAsync(cacheKey, dnsQuery, dnsTimeoutCts.Token);
        }
        finally
        {
            _inflightDns.TryRemove(cacheKey, out _);
        }
    }

    private async Task<byte[]?> QueryAndCacheUpstreamDnsAsync(string cacheKey, byte[] dnsQuery, CancellationToken ct)
    {
        byte[]? reply = await QueryDnsViaUpstreamAsync(dnsQuery, ct);
        if (reply is { Length: >= 12 })
        {
            int rcode   = reply[3] & 0x0F;
            int anCount = (reply[6] << 8) | reply[7];
            if (rcode == 0 && anCount > 0)
            {
                if (_dnsCache.Count > 1_024)
                    _dnsCache.Clear();

                byte[] cachedCopy = new byte[reply.Length];
                Buffer.BlockCopy(reply, 0, cachedCopy, 0, reply.Length);
                _dnsCache[cacheKey] = (cachedCopy, DateTimeOffset.UtcNow.Add(DnsCacheTtl));
            }
        }
        return reply;
    }

    private async Task<byte[]?> QueryDohWithTimeoutAsync(string url, byte[] dnsQuery, int timeoutMs, CancellationToken ct)
    {
        using var dohCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dohCts.CancelAfter(timeoutMs);
        try
        {
            return await QueryDohEndpointAsync(url, dnsQuery, dohCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<byte[]?> QueryDnsViaUpstreamAsync(byte[] dnsQuery, CancellationToken ct)
    {
        // 1. Prefer persistent Keep-Alive HTTP/2 DoH via literal IP 1.1.1.1 first across all upstream types:
        //    - avoids host-OS DNS resolution for the DoH hostname itself (zero DNS leak, works even when DirectPc OS DNS or 8.8.8.8:53 is blocked)
        //    - avoids stalling 1,200ms per lookup on ISPs that block or drop raw TCP/53 to 8.8.8.8.
        byte[]? dohFast = await QueryDohWithTimeoutAsync("https://1.1.1.1/dns-query", dnsQuery, 2_000, ct)
                       ?? await QueryDohWithTimeoutAsync("https://cloudflare-dns.com/dns-query", dnsQuery, 2_000, ct);
        if (dohFast is { Length: >= 12 })
            return dohFast;

        // 2. Fallback RFC 1035 DNS-over-TCP to 8.8.8.8:53 when DoH fails (not supported on HTTP-CONNECT-only proxies)
        if (_upstream.Type != ProxyType.ExternalHttp)
        {
            using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tcpCts.CancelAfter(1_200);
            Socket? dnsSock = null;
            try
            {
                EnsureUpstreamAdapterHealthyOrEngageKillSwitch();
                dnsSock = await ConnectUpstreamWithFailClosedGuardAsync("8.8.8.8", 53, tcpCts.Token);
                ConfigureHighThroughputSocket(dnsSock);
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
            catch { /* Fallback below */ }
            finally
            {
                if (dnsSock is not null)
                {
                    _killSwitch.Unregister(DeviceSerial, dnsSock);
                    try { dnsSock.Dispose(); } catch { }
                }
            }
        }

        return await QueryDohWithTimeoutAsync("https://dns.google/dns-query", dnsQuery, 2_500, ct);
    }

    private async Task<byte[]?> QueryDohEndpointAsync(string dohUrl, byte[] dnsQuery, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, dohUrl)
            {
                Version       = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                Content       = new ByteArrayContent(dnsQuery)
            };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message");
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-message"));

            using var resp = await _dohClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length >= 12 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseDnsQuestion(
        ReadOnlySpan<byte> packet,
        out string         qnameLower,
        out ushort         qtype,
        out ushort         qclass,
        out int            questionEndOffset)
    {
        qnameLower        = string.Empty;
        qtype             = 0;
        qclass            = 0;
        questionEndOffset = 0;

        if (packet.Length < 17) return false;
        if ((packet[2] & 0x80) != 0) return false; // Must be a query (QR == 0)

        int qdCount = (packet[4] << 8) | packet[5];
        if (qdCount != 1) return false;

        int pos = 12;
        var sb = new StringBuilder(64);
        while (pos < packet.Length)
        {
            byte labelLen = packet[pos++];
            if (labelLen == 0)
            {
                if (pos + 4 > packet.Length) return false;
                qtype             = (ushort)((packet[pos] << 8) | packet[pos + 1]);
                qclass            = (ushort)((packet[pos + 2] << 8) | packet[pos + 3]);
                questionEndOffset = pos + 4;
                qnameLower        = sb.ToString();
                return true;
            }

            if ((labelLen & 0xC0) != 0 || pos + labelLen > packet.Length)
                return false;

            if (sb.Length > 0) sb.Append('.');
            for (int i = 0; i < labelLen; i++)
            {
                char c = (char)packet[pos + i];
                sb.Append(c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
            }
            pos += labelLen;
        }

        return false;
    }

    private static byte[] BuildEmptyNoErrorDnsReply(ReadOnlySpan<byte> query, int questionEndOffset)
    {
        byte[] reply = new byte[questionEndOffset];
        query[..questionEndOffset].CopyTo(reply);

        // QR=1, Opcode=preserved, AA=0, TC=0, RD=preserved -> byte[2]; RA=1, Z=0, RCODE=0 (NOERROR) -> byte[3]
        reply[2] = (byte)(0x80 | (query[2] & 0x79));
        reply[3] = 0x80;
        // QDCOUNT = 1, ANCOUNT = 0, NSCOUNT = 0, ARCOUNT = 0 (strip EDNS OPT record cleanly)
        reply[4]  = 0x00;
        reply[5]  = 0x01;
        reply[6]  = 0x00;
        reply[7]  = 0x00;
        reply[8]  = 0x00;
        reply[9]  = 0x00;
        reply[10] = 0x00;
        reply[11] = 0x00;
        return reply;
    }

    private static byte[] CloneDnsReplyWithTransactionId(byte[] template, byte idHi, byte idLo)
    {
        byte[] copy = new byte[template.Length];
        Buffer.BlockCopy(template, 0, copy, 0, template.Length);
        copy[0] = idHi;
        copy[1] = idLo;
        return copy;
    }

    private void EnsureUpstreamAdapterHealthyOrEngageKillSwitch()
    {
        if (_upstream is PcVpnAdapterUpstream vpnAdapter && !vpnAdapter.IsAdapterHealthy())
        {
            _dnsCache.Clear();
            _killSwitch.Engage(DeviceSerial, KillReason.ProxyDisconnected);
            _log.LogError("[{S}] PC VPN adapter is DOWN or lost IPv4 — engaging HardKillSwitch (Fail-Closed).", DeviceSerial);
            throw new SocketException(
                (int)SocketError.NetworkDown,
                $"[{DeviceSerial}] PC VPN adapter is down — HardKillSwitch engaged (Fail-Closed).");
        }
    }

    private async ValueTask<Socket> ConnectUpstreamWithFailClosedGuardAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        try
        {
            return await _upstream.ConnectUpstreamAsync(targetHost, targetPort, ct);
        }
        catch (SocketException ex) when (
            _upstream.Type == ProxyType.PcVpnAdapter &&
            ex.SocketErrorCode is SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.AddressNotAvailable)
        {
            _dnsCache.Clear();
            _killSwitch.Engage(DeviceSerial, KillReason.ProxyDisconnected);
            _log.LogError(ex, "[{S}] PC VPN adapter connection failed ({Err}) — engaging HardKillSwitch (Fail-Closed).",
                DeviceSerial, ex.SocketErrorCode);
            throw;
        }
    }

    private static void ConfigureHighThroughputSocket(Socket socket)
    {
        try
        {
            socket.NoDelay           = true;
            socket.ReceiveBufferSize = SocketBufferBytes;
            socket.SendBufferSize    = SocketBufferBytes;
        }
        catch { }
    }

    private static (string Host, int Port) ParseHostPort(string raw, int defaultPort)
    {
        int colon = raw.LastIndexOf(':');
        if (colon > 0 && int.TryParse(raw[(colon + 1)..], out int p))
            return (raw[..colon].Trim('[', ']'), p);
        return (raw.Trim('[', ']'), defaultPort);
    }

    public ValueTask DisposeAsync() => StopAsync();

    private sealed class KillSwitchTrackedStream : NetworkStream
    {
        private readonly HardKillSwitch _killSwitch;
        private readonly string         _deviceSerial;
        private int _unregistered;

        public KillSwitchTrackedStream(Socket socket, HardKillSwitch killSwitch, string deviceSerial)
            : base(socket, ownsSocket: true)
        {
            _killSwitch   = killSwitch;
            _deviceSerial = deviceSerial;
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _unregistered, 1) == 0)
                _killSwitch.Unregister(_deviceSerial, Socket);
            base.Dispose(disposing);
        }
    }
}
