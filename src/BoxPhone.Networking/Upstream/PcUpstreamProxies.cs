// ===========================================================================
// BoxPhone.Networking.Upstream — PC-to-Phone USB Upstream Providers
//
// Delivers proxy-isolated internet over the USB cable (WiFi=OFF, 4G=OFF):
//   1. DirectPcUpstreamProxy  — UNSAFE Dev-only direct PC network. Locked by
//                               default; throws InvalidOperationException unless
//                               Environment == "Development" AND
//                               AllowUnsafePcDirectNetwork == true.
//   2. ExternalHttpProxy      — Authenticated HTTP/HTTPS proxy + MKVN Reset Link
//                               backed by shared static SocketsHttpHandler.
//   3. SmartAutoUpstreamProxy — Auto-detects SOCKS5 vs HTTP proxy protocol.
//   4. IpMetadataProbe        — Strict proxy-tunnelled IP + ASN + Hosting check
//                               enforced by AsnValidator with HTTPS ASN fallbacks
//                               (ipwho.is / ipinfo.io) on ip-api.com HTTP 429.
// ===========================================================================
using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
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

/// <summary>
/// Explicit configuration options required to unlock <see cref="DirectPcUpstreamProxy"/>
/// exclusively in a local <c>Development</c> environment.
/// </summary>
public sealed record DirectPcUpstreamOptions(
    bool    AllowUnsafePcDirectNetwork = false,
    string? EnvironmentName            = null);

/// <summary>
/// Routes phone traffic directly through the Windows PC's internet connection over USB.
/// HARD-LOCKED BY DEFAULT: Throws <see cref="InvalidOperationException"/> unless BOTH
/// <c>Environment == "Development"</c> AND <c>AllowUnsafePcDirectNetwork == true</c>.
/// </summary>
public sealed class DirectPcUpstreamProxy : IUpstreamProxy
{
    private static readonly SocketsHttpHandler SharedDirectHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 16
    };
    private static readonly HttpClient SharedHttp = new(SharedDirectHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private readonly bool   _allowUnsafePcDirectNetwork;
    private readonly string _environmentName;

    public ProxyType Type          => ProxyType.DirectPc;
    public string    LocalBindIp   => "0.0.0.0";
    public int       LocalBindPort => 0;

    public DirectPcUpstreamProxy(DirectPcUpstreamOptions options)
        : this(
            options?.AllowUnsafePcDirectNetwork ?? false,
            options?.EnvironmentName)
    {
    }

    public DirectPcUpstreamProxy(
        bool    allowUnsafePcDirectNetwork = false,
        string? environmentName            = null)
    {
        _allowUnsafePcDirectNetwork = allowUnsafePcDirectNetwork;
        _environmentName = !string.IsNullOrWhiteSpace(environmentName)
            ? environmentName.Trim()
            : (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
               ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
               ?? "Production");

        EnsureUnsafePcDirectAllowed();
    }

    private void EnsureUnsafePcDirectAllowed()
    {
        bool isDevelopment = string.Equals(_environmentName, "Development", StringComparison.OrdinalIgnoreCase);
        if (!isDevelopment || !_allowUnsafePcDirectNetwork)
        {
            throw new InvalidOperationException(
                $"DirectPcUpstreamProxy bị khóa cứng chống lộ IP thật! " +
                $"Chỉ cho phép khi Environment='Development' (hiện tại: '{_environmentName}') " +
                $"VÀ cờ AllowUnsafePcDirectNetwork=true (hiện tại: {_allowUnsafePcDirectNetwork}).");
        }
    }

    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        EnsureUnsafePcDirectAllowed();

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay           = true,
            DualMode          = true,
            ReceiveBufferSize = 262_144,
            SendBufferSize    = 262_144
        };

        try
        {
            if (IPAddress.TryParse(targetHost, out var ip))
                await socket.ConnectAsync(new IPEndPoint(ip, targetPort), ct);
            else
                await socket.ConnectAsync(targetHost, targetPort, ct);

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        EnsureUnsafePcDirectAllowed();

        var meta = await IpMetadataProbe.QueryDirectAsync(SharedHttp, ct);
        return new IpRotationResult(
            Success:               !string.IsNullOrEmpty(meta.Ip),
            NewIp:                 meta.Ip,
            OldIp:                 string.Empty,
            Asn:                   meta.Asn,
            Isp:                   meta.Isp,
            IsMobileOrResidential: !meta.IsHosting && !AsnValidator.IsDatacenterAsn(meta.Asn),
            LatencyMs:             meta.LatencyMs,
            TimezoneId:            meta.Timezone,
            FailureReason:         string.IsNullOrEmpty(meta.Ip) ? "PC has no internet connection" : null);
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        EnsureUnsafePcDirectAllowed();

        var meta = await IpMetadataProbe.QueryDirectAsync(SharedHttp, ct);
        return meta.Ip;
    }
}

/// <summary>
/// Routes phone traffic through an external HTTP/HTTPS proxy (with optional Basic Auth)
/// and supports active IP rotation via HTTP Reset Link using a shared static <see cref="SocketsHttpHandler"/>.
/// </summary>
public sealed class ExternalHttpProxy : IUpstreamProxy, IAsyncDisposable
{
    private static readonly SocketsHttpHandler SharedRotationHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 64
    };
    private static readonly HttpClient SharedRotationHttp = new(SharedRotationHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly ILogger               _log;
    private readonly ExternalSocks5Options _opts;
    private string _currentIp = string.Empty;

    public ProxyType Type          => ProxyType.ExternalHttp;
    public string    LocalBindIp   => string.Empty;
    public int       LocalBindPort => 0;

    public ExternalHttpProxy(ILogger log, ExternalSocks5Options opts)
    {
        _log  = log;
        _opts = opts;
    }

    public async ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay           = true,
            DualMode          = true,
            ReceiveBufferSize = 262_144,
            SendBufferSize    = 262_144
        };

        try
        {
            if (IPAddress.TryParse(_opts.Host, out var ip))
                await socket.ConnectAsync(new IPEndPoint(ip, _opts.Port), ct);
            else
                await socket.ConnectAsync(_opts.Host, _opts.Port, ct);

            await HttpConnectHandshakeAsync(socket, targetHost, targetPort, _opts.Username, _opts.Password, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        string oldIp = _currentIp;

        if (!string.IsNullOrWhiteSpace(_opts.ResetLinkUrl))
        {
            _log.LogInformation("[ExtHttp] Calling proxy reset link: {Url}", _opts.ResetLinkUrl);
            try
            {
                using var resp = await SharedRotationHttp.GetAsync(_opts.ResetLinkUrl, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "[ExtHttp] Reset link warning (continuing to IP check).");
            }

            // Smart fast poll (2s intervals up to 12s) so 3s rotating proxies finish fast
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(2_000, ct);
                try
                {
                    string candidate = await GetCurrentPublicIpAsync(ct);
                    if (!string.IsNullOrEmpty(candidate) &&
                        (string.IsNullOrEmpty(oldIp) || !string.Equals(candidate, oldIp, StringComparison.Ordinal)))
                    {
                        _currentIp = candidate;
                        return new IpRotationResult(true, candidate, oldIp, string.Empty, string.Empty, true, 0, string.Empty);
                    }
                }
                catch when (!ct.IsCancellationRequested) { }
            }
        }

        string current = await GetCurrentPublicIpAsync(ct);
        _currentIp = current;
        bool ok = !string.IsNullOrEmpty(current);
        return new IpRotationResult(
            ok, current, oldIp, string.Empty, string.Empty, true, 0, string.Empty,
            ok ? null : "Cannot reach internet via HTTP proxy");
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        using var socket = await ConnectUpstreamAsync("api.ipify.org", 80, ct);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        byte[] req = Encoding.ASCII.GetBytes(
            "GET /?format=text HTTP/1.1\r\nHost: api.ipify.org\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req, ct);
        await stream.FlushAsync(ct);

        (int statusCode, string body) = await IpMetadataProbe.ReadHttpResponseFastAsync(stream, ct);
        if (statusCode is >= 200 and < 300)
        {
            string[] lines = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string line in lines)
            {
                if (IPAddress.TryParse(line, out _))
                    return line;
            }
        }
        return string.Empty;
    }

    internal static async ValueTask HttpConnectHandshakeAsync(
        Socket socket, string targetHost, int targetPort,
        string? username, string? password, CancellationToken ct)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var sb = new StringBuilder(256);
        sb.Append("CONNECT ").Append(targetHost).Append(':').Append(targetPort).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(targetHost).Append(':').Append(targetPort).Append("\r\n");
        if (!string.IsNullOrEmpty(username))
        {
            string rawAuth = $"{username}:{password ?? string.Empty}";
            string b64Auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawAuth));
            sb.Append("Proxy-Authorization: Basic ").Append(b64Auth).Append("\r\n");
        }
        sb.Append("Proxy-Connection: Keep-Alive\r\n\r\n");

        byte[] reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(reqBytes, ct);
        await stream.FlushAsync(ct);

        // Read byte-by-byte up to \r\n\r\n so we NEVER over-read tunnelled TLS payload bytes!
        byte[] hdrBuf = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int    len = 0;
            byte[] one = new byte[1];
            while (len < 4096)
            {
                int n = await stream.ReadAsync(one, ct);
                if (n == 0)
                    throw new EndOfStreamException("HTTP proxy closed connection during CONNECT handshake.");
                hdrBuf[len++] = one[0];
                if (len >= 4 &&
                    hdrBuf[len - 4] == '\r' && hdrBuf[len - 3] == '\n' &&
                    hdrBuf[len - 2] == '\r' && hdrBuf[len - 1] == '\n')
                {
                    break;
                }
            }

            string statusLine = Encoding.ASCII.GetString(hdrBuf, 0, Math.Min(len, 64));
            if (!statusLine.Contains(" 200", StringComparison.Ordinal))
            {
                string firstLine = statusLine.Split('\r', '\n')[0];
                throw new SocketException((int)SocketError.ConnectionRefused,
                    $"HTTP proxy CONNECT rejected: {firstLine}");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(hdrBuf);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Auto-detecting upstream wrapper: tries SOCKS5 first (or HTTP if configured as ExternalHttp),
/// and automatically falls back to the other protocol if the proxy server speaks HTTP vs SOCKS5.
/// NEVER falls back to <see cref="DirectPcUpstreamProxy"/>.
/// </summary>
public sealed class SmartAutoUpstreamProxy : IUpstreamProxy, IAsyncDisposable
{
    private readonly ExternalSocks5Proxy _socks5;
    private readonly ExternalHttpProxy   _http;
    private volatile int _preferred; // 0 = unknown, 1 = socks5, 2 = http

    public SmartAutoUpstreamProxy(ILoggerFactory loggerFactory, ExternalSocks5Options opts, bool preferHttp = false)
    {
        _socks5    = new ExternalSocks5Proxy(loggerFactory.CreateLogger<ExternalSocks5Proxy>(), opts);
        _http      = new ExternalHttpProxy(loggerFactory.CreateLogger<ExternalHttpProxy>(), opts);
        _preferred = preferHttp ? 2 : 0;
    }

    public ProxyType Type          => _preferred == 2 ? ProxyType.ExternalHttp : ProxyType.ExternalSocks5;
    public string    LocalBindIp   => string.Empty;
    public int       LocalBindPort => 0;

    public async ValueTask<Socket> ConnectUpstreamAsync(string targetHost, int targetPort, CancellationToken ct)
    {
        if (_preferred == 1) return await _socks5.ConnectUpstreamAsync(targetHost, targetPort, ct);
        if (_preferred == 2) return await _http.ConnectUpstreamAsync(targetHost, targetPort, ct);

        try
        {
            var s = await _socks5.ConnectUpstreamAsync(targetHost, targetPort, ct);
            _preferred = 1;
            return s;
        }
        catch when (!ct.IsCancellationRequested)
        {
            var s = await _http.ConnectUpstreamAsync(targetHost, targetPort, ct);
            _preferred = 2;
            return s;
        }
    }

    public async ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        if (_preferred == 0)
        {
            try { _ = await GetCurrentPublicIpAsync(ct); }
            catch when (!ct.IsCancellationRequested) { }
        }

        if (_preferred == 1) return await _socks5.RotateIpAsync(ct);
        if (_preferred == 2) return await _http.RotateIpAsync(ct);

        try
        {
            var res = await _socks5.RotateIpAsync(ct);
            if (res.Success) { _preferred = 1; return res; }
        }
        catch when (!ct.IsCancellationRequested) { }

        var httpRes = await _http.RotateIpAsync(ct);
        if (httpRes.Success) _preferred = 2;
        return httpRes;
    }

    public async ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        if (_preferred == 1) return await _socks5.GetCurrentPublicIpAsync(ct);
        if (_preferred == 2) return await _http.GetCurrentPublicIpAsync(ct);
        try
        {
            string ip = await _socks5.GetCurrentPublicIpAsync(ct);
            if (!string.IsNullOrEmpty(ip)) { _preferred = 1; return ip; }
        }
        catch when (!ct.IsCancellationRequested) { }

        string httpIp = await _http.GetCurrentPublicIpAsync(ct);
        if (!string.IsNullOrEmpty(httpIp)) _preferred = 2;
        return httpIp;
    }

    public async ValueTask DisposeAsync()
    {
        await _socks5.DisposeAsync();
        await _http.DisposeAsync();
    }
}

/// <summary>
/// Queries public IP, ISP, Org, ASN, Hosting/Proxy flags, and Timezone strictly through an
/// <see cref="IUpstreamProxy"/> and validates clean Residential/Mobile status via <see cref="AsnValidator"/>.
/// If <c>ip-api.com</c> returns HTTP 429 or is unreachable, falls back to HTTPS ASN providers
/// (<c>https://ipwho.is/</c> and <c>https://ipinfo.io/json</c>) over the same proxy socket —
/// NEVER blindly marks an unverified IP as clean.
/// </summary>
public static class IpMetadataProbe
{
    private const string IpApiQueryPath =
        "/json/?fields=status,countryCode,timezone,isp,org,as,hosting,proxy,query";

    public sealed record IpMeta(
        string Ip,
        string Isp,
        string Asn,
        string Timezone,
        string CountryCode,
        int    LatencyMs,
        string Org       = "",
        bool   IsHosting = false,
        bool   IsProxy   = false);

    public static async ValueTask<IpMeta> QueryViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        IpMeta? resolved = null;
        Exception? lastProbeError = null;

        // 1. Primary provider: ip-api.com with full ASN + hosting + proxy + org fields
        try
        {
            resolved = await TryQueryIpApiViaProxyAsync(proxy, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            lastProbeError = ex;
        }

        // 2. Fallback #1 on HTTP 429 / port 80 block: https://ipwho.is/ via proxy TLS socket
        if (resolved is null)
        {
            try
            {
                resolved = await TryQueryIpWhoIsViaProxyAsync(proxy, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastProbeError = ex;
            }
        }

        // 3. Fallback #2: https://ipinfo.io/json via proxy TLS socket
        if (resolved is null)
        {
            try
            {
                resolved = await TryQueryIpInfoViaProxyAsync(proxy, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastProbeError = ex;
            }
        }

        if (resolved is null || string.IsNullOrWhiteSpace(resolved.Ip))
        {
            throw new InvalidOperationException(
                $"Không thể kiểm định ASN/Hosting của Proxy từ tất cả nguồn xác thực ({lastProbeError?.Message ?? "no response"}) — Giữ khóa cứng HardKillSwitch!",
                lastProbeError);
        }

        // 4. Mandatory hard validation via AsnValidator: rejects hosting=true & Datacenter/Cloud/VPN ASNs
        AsnValidator.EnsureCleanMetadata(
            ip:        resolved.Ip,
            asn:       resolved.Asn,
            isp:       resolved.Isp,
            org:       resolved.Org,
            isHosting: resolved.IsHosting);

        return resolved;
    }

    private static async ValueTask<IpMeta?> TryQueryIpApiViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        using var ipApiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ipApiCts.CancelAfter(5_000);

        var sw = Stopwatch.StartNew();
        using var socket = await proxy.ConnectUpstreamAsync("ip-api.com", 80, ipApiCts.Token);
        await using var stream = new NetworkStream(socket, ownsSocket: false);

        byte[] req = Encoding.ASCII.GetBytes(
            $"GET {IpApiQueryPath} HTTP/1.1\r\n" +
            "Host: ip-api.com\r\nUser-Agent: curl/8.5.0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req, ipApiCts.Token);
        await stream.FlushAsync(ipApiCts.Token);

        (int statusCode, string body) = await ReadHttpResponseFastAsync(stream, ipApiCts.Token);
        sw.Stop();

        if (statusCode == 429)
            throw new HttpRequestException("ip-api.com rate limited (HTTP 429).");
        if (statusCode is < 200 or >= 300)
            throw new HttpRequestException($"ip-api.com returned HTTP {statusCode}.");

        int idx = body.IndexOf('{');
        if (idx < 0) return null;

        var meta = ParseIpApiJson(body[idx..], (int)sw.ElapsedMilliseconds, requireSuccessStatus: true);
        return string.IsNullOrWhiteSpace(meta.Ip) ? null : meta;
    }

    private static async ValueTask<IpMeta?> TryQueryIpWhoIsViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tlsCts.CancelAfter(6_000);

        var sw = Stopwatch.StartNew();
        string body = await QueryHttpsJsonViaProxyAsync(proxy, "ipwho.is", "/", tlsCts.Token);
        sw.Stop();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.TryGetProperty("success", out var okProp) && okProp.ValueKind == JsonValueKind.False)
            return null;

        string ip = GetString(root, "ip");
        if (string.IsNullOrWhiteSpace(ip)) return null;

        string cc = GetString(root, "country_code");
        string tz = string.Empty;
        if (root.TryGetProperty("timezone", out var tzObj) && tzObj.ValueKind == JsonValueKind.Object)
            tz = GetString(tzObj, "id");

        string asn = string.Empty;
        string isp = string.Empty;
        string org = string.Empty;
        if (root.TryGetProperty("connection", out var connObj) && connObj.ValueKind == JsonValueKind.Object)
        {
            isp = GetString(connObj, "isp");
            org = GetString(connObj, "org");
            if (connObj.TryGetProperty("asn", out var asnProp))
            {
                string asnNum = asnProp.ValueKind == JsonValueKind.Number
                    ? asnProp.GetInt64().ToString()
                    : (asnProp.GetString() ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(asnNum))
                {
                    string prefix = asnNum.StartsWith("AS", StringComparison.OrdinalIgnoreCase) ? asnNum : $"AS{asnNum}";
                    string label  = !string.IsNullOrWhiteSpace(org) ? org : isp;
                    asn = string.IsNullOrWhiteSpace(label) ? prefix : $"{prefix} {label}";
                }
            }
        }

        bool isHosting = false;
        bool isProxy   = false;
        if (root.TryGetProperty("security", out var secObj) && secObj.ValueKind == JsonValueKind.Object)
        {
            isHosting = GetBool(secObj, "hosting");
            isProxy   = GetBool(secObj, "proxy") || GetBool(secObj, "vpn");
        }

        tz = NormalizeVietnamTimezone(cc, tz);
        return new IpMeta(ip, string.IsNullOrWhiteSpace(isp) ? org : isp, asn, tz, cc, (int)sw.ElapsedMilliseconds, org, isHosting, isProxy);
    }

    private static async ValueTask<IpMeta?> TryQueryIpInfoViaProxyAsync(IUpstreamProxy proxy, CancellationToken ct)
    {
        using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tlsCts.CancelAfter(6_000);

        var sw = Stopwatch.StartNew();
        string body = await QueryHttpsJsonViaProxyAsync(proxy, "ipinfo.io", "/json", tlsCts.Token);
        sw.Stop();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        string ip  = GetString(root, "ip");
        if (string.IsNullOrWhiteSpace(ip)) return null;

        string cc  = GetString(root, "country");
        string tz  = NormalizeVietnamTimezone(cc, GetString(root, "timezone"));
        string org = GetString(root, "org"); // Format: "AS7552 Viettel Group"

        bool isHosting = false;
        bool isProxy   = false;
        if (root.TryGetProperty("privacy", out var privObj) && privObj.ValueKind == JsonValueKind.Object)
        {
            isHosting = GetBool(privObj, "hosting");
            isProxy   = GetBool(privObj, "proxy") || GetBool(privObj, "vpn");
        }

        return new IpMeta(ip, org, org, tz, cc, (int)sw.ElapsedMilliseconds, org, isHosting, isProxy);
    }

    private static async ValueTask<string> QueryHttpsJsonViaProxyAsync(
        IUpstreamProxy proxy, string host, string path, CancellationToken ct)
    {
        using var socket = await proxy.ConnectUpstreamAsync(host, 443, ct);
        await using var rawStream = new NetworkStream(socket, ownsSocket: false);
        await using var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true);
        await tlsStream.AuthenticateAsClientAsync(host, null, System.Security.Authentication.SslProtocols.None, checkCertificateRevocation: false);

        byte[] req = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\n" +
            $"Host: {host}\r\n" +
            "Accept: application/json\r\n" +
            "User-Agent: curl/8.5.0\r\n" +
            "Connection: close\r\n\r\n");

        await tlsStream.WriteAsync(req, ct);
        await tlsStream.FlushAsync(ct);

        (int statusCode, string body) = await ReadHttpResponseFastAsync(tlsStream, ct);
        if (statusCode is < 200 or >= 300)
            throw new HttpRequestException($"{host} returned HTTP {statusCode}.");

        int idx = body.IndexOf('{');
        int end = body.LastIndexOf('}');
        if (idx < 0 || end < idx)
            throw new InvalidDataException($"{host} did not return valid JSON.");

        return body[idx..(end + 1)];
    }

    internal static async ValueTask<string> ReadHttpBodyFastAsync(Stream stream, CancellationToken ct)
    {
        var (_, body) = await ReadHttpResponseFastAsync(stream, ct);
        return body;
    }

    /// <summary>
    /// Reads an HTTP/1.1 status code + response body without waiting for TCP FIN when an upstream
    /// proxy keeps Proxy-Connection alive despite Connection: close.
    /// </summary>
    internal static async ValueTask<(int StatusCode, string Body)> ReadHttpResponseFastAsync(Stream stream, CancellationToken ct)
    {
        byte[] buf = new byte[16_384];
        int total = 0;
        int headerEnd = -1;
        int contentLength = -1;
        int statusCode = 200;

        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
            if (n == 0) break;
            total += n;

            if (headerEnd < 0)
            {
                for (int i = 0; i <= total - 4; i++)
                {
                    if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                    {
                        headerEnd = i + 4;
                        string hdrs = Encoding.ASCII.GetString(buf, 0, i);
                        string[] lines = hdrs.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        if (lines.Length > 0)
                        {
                            string[] statusParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (statusParts.Length >= 2 && int.TryParse(statusParts[1], out int parsedCode))
                                statusCode = parsedCode;
                        }
                        foreach (string line in lines)
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                int.TryParse(line["Content-Length:".Length..].Trim(), out int cl))
                            {
                                contentLength = cl;
                            }
                        }
                        break;
                    }
                }
            }

            if (headerEnd >= 0)
            {
                int bodyBytes = total - headerEnd;
                if (contentLength >= 0 && bodyBytes >= contentLength)
                    break;

                if (contentLength < 0 && bodyBytes > 0)
                {
                    string partial = Encoding.UTF8.GetString(buf, headerEnd, bodyBytes);
                    if (HasBalancedJsonObject(partial) || partial.EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal))
                        break;
                }
            }
        }

        if (headerEnd < 0 || headerEnd >= total)
            return (statusCode, string.Empty);

        int take = contentLength >= 0 ? Math.Min(contentLength, total - headerEnd) : (total - headerEnd);
        return (statusCode, Encoding.UTF8.GetString(buf, headerEnd, take).Trim());
    }

    private static bool HasBalancedJsonObject(string text)
    {
        int start = text.IndexOf('{');
        if (start < 0) return false;
        int depth = 0;
        bool inStr = false;
        bool esc = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (esc) { esc = false; continue; }
            if (c == '\\') { esc = true; continue; }
            if (c == '"') { inStr = !inStr; continue; }
            if (inStr) continue;
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return true;
            }
        }
        return false;
    }

    public static async ValueTask<IpMeta> QueryDirectAsync(HttpClient http, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string j = await http.GetStringAsync(
            $"http://ip-api.com{IpApiQueryPath}", ct);
        sw.Stop();
        return ParseIpApiJson(j, (int)sw.ElapsedMilliseconds, requireSuccessStatus: false);
    }

    internal static IpMeta ParseIpApiJson(string json, int latencyMs, bool requireSuccessStatus)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string status = GetString(root, "status");
        if (requireSuccessStatus && !string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
            return new IpMeta(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, latencyMs);

        string cc = GetString(root, "countryCode");
        string tz = NormalizeVietnamTimezone(cc, GetString(root, "timezone"));

        return new IpMeta(
            Ip:          GetString(root, "query"),
            Isp:         GetString(root, "isp"),
            Asn:         GetString(root, "as"),
            Timezone:    tz,
            CountryCode: cc,
            LatencyMs:   latencyMs,
            Org:         GetString(root, "org"),
            IsHosting:   GetBool(root, "hosting"),
            IsProxy:     GetBool(root, "proxy"));
    }

    private static string NormalizeVietnamTimezone(string cc, string tz)
    {
        if (string.Equals(cc, "VN", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(tz) || string.Equals(tz, "Asia/Bangkok", StringComparison.OrdinalIgnoreCase)))
        {
            return "Asia/Ho_Chi_Minh";
        }
        return tz;
    }

    private static string GetString(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String
            ? (p.GetString() ?? string.Empty)
            : string.Empty;

    private static bool GetBool(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.True;
}
