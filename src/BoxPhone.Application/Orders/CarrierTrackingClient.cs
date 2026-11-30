namespace BoxPhone.Application.Orders;

/// <summary>
/// Aggregates all registered <see cref="ICarrierTrackingAdapter"/> implementations using a pooled <see cref="HttpClient"/>.
/// </summary>
public sealed class CarrierTrackingClient
{
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 32
    };
    private static readonly HttpClient SharedHttp = new(SharedHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private readonly IReadOnlyList<ICarrierTrackingAdapter> _adapters;
    private readonly HttpClient                             _http;
    private readonly ILogger<CarrierTrackingClient>         _log;

    public CarrierTrackingClient(
        ILogger<CarrierTrackingClient>        log,
        IConfiguration?                       config   = null,
        IEnumerable<ICarrierTrackingAdapter>? adapters = null,
        HttpClient?                           http     = null)
    {
        _log  = log;
        _http = http ?? SharedHttp;
        _adapters = adapters?.ToList() ??
        [
            new SpxExpressTrackingAdapter(),
            new GhnTrackingAdapter(config),
            new JtExpressTrackingAdapter(config)
        ];
    }

    public async Task<CarrierTrackingLookupResult?> TrackAsync(
        string carrierCode, string trackingNumber, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackingNumber))
            return null;

        string tn = trackingNumber.Trim();
        string resolvedCarrier = string.IsNullOrWhiteSpace(carrierCode)
            ? OrderCaptureCoordinator.DetectCarrierCode(tn)
            : carrierCode;

        foreach (var adapter in _adapters)
        {
            if (!adapter.CanHandle(resolvedCarrier, tn))
                continue;

            try
            {
                var res = await adapter.QueryAsync(tn, _http, ct);
                if (res is { Success: true })
                    return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "[CarrierTracking] Adapter {Adapter} lookup warning for {Tn}.",
                    adapter.CarrierCode, tn);
            }
        }

        return null;
    }
}
