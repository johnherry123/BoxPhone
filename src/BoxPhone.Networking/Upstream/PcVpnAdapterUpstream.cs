using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using BoxPhone.Networking.IpVerification;

namespace BoxPhone.Networking.Upstream;

/// <summary>
/// Configuration for binding outbound device traffic strictly to a PC-side VPN virtual network adapter
/// (e.g. WireGuard Tunnel, Wintun, TAP-Windows, OpenVPN).
/// </summary>
public sealed record PcVpnAdapterOptions(
    string  AdapterNameOrDescription,
    string? FallbackDnsServer = "8.8.8.8");

/// <summary>
/// Snapshot of a resolved PC VPN network interface.
/// </summary>
public sealed record PcVpnAdapterEndpoint(
    string     AdapterName,
    bool       IsUp,
    IPAddress? UnicastIpv4,
    IPAddress? DnsIpv4,
    int        InterfaceIndex = 0);

/// <summary>
/// Routes phone traffic strictly through a PC-side VPN virtual adapter by calling
/// <c>Socket.Bind(new IPEndPoint(pcVpnIpv4, 0))</c> on every outbound socket before connecting.
/// Enforces Fail-Closed behavior: if the VPN adapter is down or loses its IPv4 address,
/// throws <see cref="SocketException"/> (<see cref="SocketError.NetworkDown"/>) and NEVER falls back to the PC's LAN/Wi-Fi NIC.
/// </summary>
public sealed class PcVpnAdapterUpstream : IUpstreamProxy, IAsyncDisposable
{
    private static readonly string[] KnownVpnKeywords =
        ["wireguard", "wintun", "tap-windows", "openvpn", "tun", "nordlynx", "protonvpn", " Mullvad", "sing-box"];

    private readonly ILogger?                        _log;
    private readonly PcVpnAdapterOptions             _opts;
    private readonly Func<PcVpnAdapterEndpoint?>?    _resolverOverride;
    private string _currentIp = string.Empty;

    public ProxyType Type => ProxyType.PcVpnAdapter;

    public string LocalBindIp
    {
        get
        {
            var ep = TryResolveAdapterEndpoint();
            return ep is { IsUp: true, UnicastIpv4: not null } ? ep.UnicastIpv4.ToString() : string.Empty;
        }
    }

    public int LocalBindPort => 0;

    public PcVpnAdapterUpstream(
        PcVpnAdapterOptions          opts,
        ILogger?                     log              = null,
        Func<PcVpnAdapterEndpoint?>? resolverOverride = null)
    {
        ArgumentNullException.ThrowIfNull(opts);
        _opts             = opts;
        _log              = log;
        _resolverOverride = resolverOverride;
    }

    /// <summary>
    /// Returns true only when the configured PC VPN adapter is currently <see cref="OperationalStatus.Up"/>
    /// and holds a valid non-loopback, non-APIPA IPv4 unicast address.
    /// </summary>
    public bool IsAdapterHealthy()
    {
        var ep = TryResolveAdapterEndpoint();
        return ep is { IsUp: true, UnicastIpv4: not null } && IsValidVpnIpv4(ep.UnicastIpv4);
    }

    public PcVpnAdapterEndpoint ResolveActiveVpnEndpointOrThrow()
    {
        var ep = TryResolveAdapterEndpoint();
        if (ep is null || !ep.IsUp || ep.UnicastIpv4 is null || !IsValidVpnIpv4(ep.UnicastIpv4))
        {
            throw new SocketException(
                (int)SocketError.NetworkDown,
                $"Fail-Closed: Card mạng VPN trên PC ('{_opts.AdapterNameOrDescription}') đang tắt (Down) hoặc mất địa chỉ IPv4 — đã ngắt kết nối để chống rò rỉ ra mạng LAN/Wi-Fi gốc!");
        }
        return ep;
    }

    public PcVpnAdapterEndpoint? TryResolveAdapterEndpoint()
    {
        if (_resolverOverride is not null)
            return _resolverOverride();

        return FindVpnAdapterEndpoint(_opts.AdapterNameOrDescription, _opts.FallbackDnsServer);
    }

    public static PcVpnAdapterEndpoint? FindVpnAdapterEndpoint(
        string? adapterNameOrDescription,
        string? fallbackDnsServer = "8.8.8.8")
    {
        string query = (adapterNameOrDescription ?? string.Empty).Trim();
        bool matchAnyVpn = string.IsNullOrEmpty(query) ||
                           string.Equals(query, "auto", StringComparison.OrdinalIgnoreCase);

        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { return null; }

        IPAddress? fallbackDns = IPAddress.TryParse(fallbackDnsServer, out var parsedDns) &&
                                 parsedDns.AddressFamily == AddressFamily.InterNetwork
            ? parsedDns
            : IPAddress.Parse("8.8.8.8");

        foreach (var nic in interfaces)
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            bool nameMatches = !matchAnyVpn
                ? (nic.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   nic.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   nic.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                : KnownVpnKeywords.Any(k =>
                    nic.Name.Contains(k.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    nic.Description.Contains(k.Trim(), StringComparison.OrdinalIgnoreCase));

            if (!nameMatches)
                continue;

            bool isUp = nic.OperationalStatus == OperationalStatus.Up;
            IPAddress? unicastIpv4 = null;
            IPAddress? dnsIpv4     = null;
            int        ifIndex     = 0;

            try
            {
                var ipProps = nic.GetIPProperties();
                unicastIpv4 = ipProps.UnicastAddresses
                    .Select(u => u.Address)
                    .FirstOrDefault(IsValidVpnIpv4);

                dnsIpv4 = ipProps.DnsAddresses
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

                ifIndex = ipProps.GetIPv4Properties()?.Index ?? 0;
            }
            catch { }

            if (isUp && unicastIpv4 is not null)
            {
                return new PcVpnAdapterEndpoint(nic.Name, true, unicastIpv4, dnsIpv4 ?? fallbackDns, ifIndex);
            }
        }

        return null;
    }

    private static bool IsValidVpnIpv4(IPAddress? ip)
    {
        if (ip is null || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
            return false;
        byte[] b = ip.GetAddressBytes();
        if (b[0] == 0) return false;
        if (b[0] == 169 && b[1] == 254) return false; // APIPA link-local
        return true;
    }

    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        var ep = ResolveActiveVpnEndpointOrThrow();
        IPAddress bindIp = ep.UnicastIpv4!;
        IPAddress dnsIp  = ep.DnsIpv4 ?? IPAddress.Parse("8.8.8.8");

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay           = true,
            ReceiveBufferSize = 262_144,
            SendBufferSize    = 262_144
        };

        try
        {
            // Mandatory bind to the PC VPN adapter's IPv4 address + Windows IP_UNICAST_IF (option 31)
            BindSocketToVpnInterface(socket, bindIp, ep.InterfaceIndex);

            IPAddress targetIp;
            if (IPAddress.TryParse(targetHost, out var parsedIp))
            {
                if (parsedIp.AddressFamily != AddressFamily.InterNetwork)
                    throw new SocketException((int)SocketError.AddressFamilyNotSupported, "PcVpnAdapterUpstream is IPv4-only.");

                // Redirect internal 8.8.8.8:53 DNS probes to the VPN adapter's configured DNS server
                targetIp = (targetPort == 53 && parsedIp.Equals(IPAddress.Parse("8.8.8.8")))
                    ? dnsIp
                    : parsedIp;
            }
            else
            {
                targetIp = await ResolveDomainOverBoundVpnSocketAsync(targetHost, bindIp, dnsIp, ct, ep.InterfaceIndex);
            }

            await socket.ConnectAsync(new IPEndPoint(targetIp, targetPort), ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Binds an IPv4 socket strictly to <paramref name="bindIp"/> and sets Windows <c>IP_UNICAST_IF</c> (SocketOptionName 31)
    /// in network byte order (<see cref="IPAddress.HostToNetworkOrder(int)"/>) to defeat the Windows Weak Host Model.
    /// </summary>
    internal static void BindSocketToVpnInterface(Socket socket, IPAddress bindIp, int interfaceIndex)
    {
        socket.Bind(new IPEndPoint(bindIp, 0));
        if (interfaceIndex > 0 && OperatingSystem.IsWindows())
        {
            const SocketOptionName IpUnicastIf = (SocketOptionName)31;
            int netOrderIfIndex = IPAddress.HostToNetworkOrder(interfaceIndex);
            socket.SetSocketOption(SocketOptionLevel.IP, IpUnicastIf, netOrderIfIndex);
        }
    }

    /// <summary>
    /// Resolves an IPv4 A record using RFC 1035 DNS-over-TCP strictly through a socket bound to <paramref name="bindIp"/>
    /// so the Windows default network interface DNS resolver is never used.
    /// </summary>
    internal static async ValueTask<IPAddress> ResolveDomainOverBoundVpnSocketAsync(
        string domain, IPAddress bindIp, IPAddress dnsServerIp, CancellationToken ct, int interfaceIndex = 0)
    {
        byte[] query = BuildDnsARecordQuery(domain);
        using var dnsSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        BindSocketToVpnInterface(dnsSocket, bindIp, interfaceIndex);

        using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dnsCts.CancelAfter(4_000);
        await dnsSocket.ConnectAsync(new IPEndPoint(dnsServerIp, 53), dnsCts.Token);

        await using var stream = new NetworkStream(dnsSocket, ownsSocket: false);
        byte[] framed = new byte[2 + query.Length];
        BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(0, 2), (ushort)query.Length);
        Buffer.BlockCopy(query, 0, framed, 2, query.Length);

        await stream.WriteAsync(framed, dnsCts.Token);
        await stream.FlushAsync(dnsCts.Token);

        byte[] lenBuf = new byte[2];
        await ReadExactBytesAsync(stream, lenBuf, dnsCts.Token);
        int respLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
        if (respLen is < 12 or > 16_384)
            throw new SocketException((int)SocketError.HostNotFound, $"Invalid DNS response length ({respLen}) for '{domain}'.");

        byte[] resp = new byte[respLen];
        await ReadExactBytesAsync(stream, resp, dnsCts.Token);

        IPAddress? resolved = ParseFirstARecordFromDnsResponse(resp);
        if (resolved is null)
            throw new SocketException((int)SocketError.HostNotFound, $"No IPv4 A record returned via VPN DNS for '{domain}'.");

        return resolved;
    }

    internal static byte[] BuildDnsARecordQuery(string domain)
    {
        string clean = domain.Trim().TrimEnd('.');
        string[] labels = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);

        using var ms = new MemoryStream(64);
        Span<byte> hdr = stackalloc byte[12];
        RandomNumberGenerator.Fill(hdr[..2]);
        hdr[2] = 0x01; // RD = 1
        hdr[3] = 0x00;
        hdr[4] = 0x00;
        hdr[5] = 0x01; // QDCOUNT = 1
        ms.Write(hdr);

        foreach (string label in labels)
        {
            byte[] lb = Encoding.ASCII.GetBytes(label);
            if (lb.Length is 0 or > 63)
                throw new ArgumentException($"Invalid DNS label '{label}'.", nameof(domain));
            ms.WriteByte((byte)lb.Length);
            ms.Write(lb);
        }
        ms.WriteByte(0x00); // root label

        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail[0..2], 1); // QTYPE = A (1)
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..4], 1); // QCLASS = IN (1)
        ms.Write(tail);
        return ms.ToArray();
    }

    internal static IPAddress? ParseFirstARecordFromDnsResponse(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12) return null;
        int rcode = packet[3] & 0x0F;
        if (rcode != 0) return null;

        int qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
        int anCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6, 2));
        if (anCount <= 0) return null;

        int pos = 12;
        for (int q = 0; q < qdCount; q++)
        {
            pos = SkipDnsName(packet, pos);
            if (pos < 0 || pos + 4 > packet.Length) return null;
            pos += 4;
        }

        for (int a = 0; a < anCount; a++)
        {
            pos = SkipDnsName(packet, pos);
            if (pos < 0 || pos + 10 > packet.Length) return null;

            ushort type  = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos, 2));
            ushort cls   = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos + 2, 2));
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos + 8, 2));
            pos += 10;

            if (pos + rdLen > packet.Length) return null;
            if (type == 1 && cls == 1 && rdLen == 4)
                return new IPAddress(packet.Slice(pos, 4));

            pos += rdLen;
        }

        return null;
    }

    private static int SkipDnsName(ReadOnlySpan<byte> packet, int pos)
    {
        int jumps = 0;
        while (pos < packet.Length && jumps++ < 64)
        {
            byte len = packet[pos];
            if (len == 0) return pos + 1;
            if ((len & 0xC0) == 0xC0)
                return (pos + 2 <= packet.Length) ? pos + 2 : -1;
            if ((len & 0xC0) != 0)
                return -1;
            pos += 1 + len;
        }
        return -1;
    }

    private static async ValueTask ReadExactBytesAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[total..], ct);
            if (n == 0) throw new EndOfStreamException("Unexpected EOF on VPN DNS TCP stream.");
            total += n;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        string oldIp = _currentIp;
        try
        {
            var meta = await IpMetadataProbe.QueryViaProxyAsync(this, ct);
            _currentIp = meta.Ip;
            bool ok = !string.IsNullOrEmpty(meta.Ip);
            return new IpRotationResult(
                Success:               ok,
                NewIp:                 meta.Ip,
                OldIp:                 oldIp,
                Asn:                   meta.Asn,
                Isp:                   meta.Isp,
                IsMobileOrResidential: !meta.IsHosting && !AsnValidator.IsDatacenterAsn(meta.Asn),
                LatencyMs:             meta.LatencyMs,
                TimezoneId:            meta.Timezone,
                FailureReason:         ok ? null : "PC VPN adapter returned empty public IP");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError(ex, "[PcVpnAdapter:{Adapter}] IP verification failed.", _opts.AdapterNameOrDescription);
            return new IpRotationResult(
                false, string.Empty, oldIp, string.Empty, string.Empty, false, 0, string.Empty,
                ex.Message);
        }
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        using var socket = await ConnectUpstreamAsync("api.ipify.org", 80, ct);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        byte[] req = "GET /?format=text HTTP/1.1\r\nHost: api.ipify.org\r\nConnection: close\r\n\r\n"u8.ToArray();
        await stream.WriteAsync(req, ct);
        await stream.FlushAsync(ct);

        (int statusCode, string body) = await IpMetadataProbe.ReadHttpResponseFastAsync(stream, ct);
        if (statusCode is >= 200 and < 300)
        {
            foreach (string line in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IPAddress.TryParse(line, out _))
                {
                    _currentIp = line;
                    return line;
                }
            }
        }
        return string.Empty;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
