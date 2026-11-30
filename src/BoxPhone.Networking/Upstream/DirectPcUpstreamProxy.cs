using BoxPhone.Networking.IpVerification;

namespace BoxPhone.Networking.Upstream;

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
