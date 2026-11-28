// ===========================================================================
// BoxPhone.Server.Orders — CarrierTrackingClient & OrderTrackingBackgroundService
//
// Dual Zero-Touch + Scheduled UI Shopee Order Tracking Engine:
//   1. CarrierTrackingClient:
//        • Queries carrier tracking APIs directly without opening the Shopee app
//          (built-in real JSON parser for SPX Express + extensible adapters for GHN / J&T).
//        • Deterministically maps carrier status to 3 canonical ShopeeOrderStatus values:
//            - ConfirmedCompleted (IsFinalState = true)
//            - InTransit          (IsFinalState = false)
//            - CancelledOrFailed  (IsFinalState = true)
//   2. Scheduled DeviceActor UI/OCR Screen Check:
//        • For non-final orders still lacking a TrackingNumber, inspects idle devices
//          at fixed GMT+7 windows (or via on-demand API) to extract status & tracking numbers.
//   3. Strict Final-State Lock:
//        • Any order with IsFinalState == true is permanently locked and skipped.
// ===========================================================================
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Server.Services;

namespace BoxPhone.Server.Orders;

public sealed record CarrierTrackingLookupResult(
    bool              Success,
    ShopeeOrderStatus Status,
    bool              IsFinalState,
    string            RawStatusText,
    string            CarrierCode);

public interface ICarrierTrackingAdapter
{
    string CarrierCode { get; }
    bool CanHandle(string carrierCode, string trackingNumber);
    Task<CarrierTrackingLookupResult?> QueryAsync(string trackingNumber, HttpClient http, CancellationToken ct);
}

/// <summary>
/// Deterministic 3-group status classifier and final-state transition guard.
/// </summary>
public static class ShopeeStatusMapper
{
    private static readonly string[] CancelledOrFailedKeywords =
    [
        "đã hủy", "bị hủy", "hủy đơn", "huỷ đơn", "đã huỷ",
        "cancelled", "canceled",
        "giao thất bại", "giao hàng thất bại", "không giao thành công", "giao không thành công",
        "delivery failed", "delivery unsuccessful", "undeliverable",
        "chuyển hoàn", "hoàn hàng", "hoàn trả", "đang hoàn", "đã hoàn",
        "returning", "returned", "return to sender", "return_to_sender",
        "lost", "damaged", "thất lạc", "hư hỏng"
    ];

    private static readonly string[] CompletedKeywords =
    [
        "giao hàng thành công", "giao thành công", "đã giao hàng", "đơn hàng đã giao",
        "người mua xác nhận đã nhận", "đã nhận được hàng",
        "đơn hàng đã hoàn thành", "hoàn thành",
        "delivered", "completed", "delivery successful"
    ];

    /// <summary>
    /// Maps any raw Vietnamese or English carrier/UI status string to the 3 canonical
    /// <see cref="ShopeeOrderStatus"/> values and determines <c>IsFinalState</c>.
    /// </summary>
    public static (ShopeeOrderStatus Status, bool IsFinalState) ClassifyStatus(string? rawStatusText)
    {
        if (string.IsNullOrWhiteSpace(rawStatusText))
            return (ShopeeOrderStatus.InTransit, false);

        string normalized = rawStatusText.Trim().ToLowerInvariant();

        // Check Cancelled / Failed / Returning / Returned first so phrases like
        // "Giao không thành công - Chuyển hoàn" never misclassify as "giao thành công"!
        foreach (string kw in CancelledOrFailedKeywords)
        {
            if (normalized.Contains(kw, StringComparison.Ordinal))
                return (ShopeeOrderStatus.CancelledOrFailed, true);
        }

        foreach (string kw in CompletedKeywords)
        {
            if (normalized.Contains(kw, StringComparison.Ordinal))
                return (ShopeeOrderStatus.ConfirmedCompleted, true);
        }

        return (ShopeeOrderStatus.InTransit, false);
    }

    /// <summary>
    /// Applies a status update onto <paramref name="order"/> ONLY if <see cref="ShopeeOrderEntity.IsFinalState"/>
    /// is currently <c>false</c>. Once finalized, orders are immutable against further polling.
    /// </summary>
    public static bool TryApplyStatusUpdate(
        ShopeeOrderEntity order,
        ShopeeOrderStatus nextStatus,
        string?           rawStatusText,
        DateTimeOffset    checkedUtc)
    {
        ArgumentNullException.ThrowIfNull(order);

        // HARD INVARIANT: Finalized orders are permanently locked and never mutate status again.
        if (order.IsFinalState)
            return false;

        bool nextFinal = nextStatus is ShopeeOrderStatus.ConfirmedCompleted or ShopeeOrderStatus.CancelledOrFailed;
        bool statusChanged = order.Status != nextStatus || order.IsFinalState != nextFinal;

        order.Status         = nextStatus;
        order.IsFinalState   = nextFinal;
        order.LastCheckedUtc = checkedUtc;
        if (!string.IsNullOrWhiteSpace(rawStatusText))
            order.RawStatusText = rawStatusText.Trim();

        if (statusChanged && order.SyncedToT3)
        {
            // Mark dirty so updated final status can be included in next T3 sync
            order.SyncedToT3 = false;
        }

        return true;
    }
}

/// <summary>
/// Real JSON tracking adapter for SPX Express Vietnam:
/// <c>https://spx.vn/api/v2/fleet_order/tracking/search?sls_tracking_number={tn}</c>.
/// </summary>
public sealed class SpxExpressTrackingAdapter : ICarrierTrackingAdapter
{
    public string CarrierCode => "SPX";

    public bool CanHandle(string carrierCode, string trackingNumber)
        => string.Equals(carrierCode, "SPX", StringComparison.OrdinalIgnoreCase)
        || trackingNumber.StartsWith("SPXVN", StringComparison.OrdinalIgnoreCase)
        || trackingNumber.StartsWith("VN", StringComparison.OrdinalIgnoreCase);

    public async Task<CarrierTrackingLookupResult?> QueryAsync(
        string trackingNumber, HttpClient http, CancellationToken ct)
    {
        string url = $"https://spx.vn/api/v2/fleet_order/tracking/search?sls_tracking_number={Uri.EscapeDataString(trackingNumber.Trim())}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        string json = await resp.Content.ReadAsStringAsync(ct);
        return ParseSpxTrackingJson(json);
    }

    public static CarrierTrackingLookupResult? ParseSpxTrackingJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("retcode", out var retCode) &&
            retCode.ValueKind == JsonValueKind.Number &&
            retCode.GetInt32() != 0)
        {
            return null;
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        string latestSummary = string.Empty;
        string milestoneName = string.Empty;

        if (data.TryGetProperty("sls_tracking_info", out var slsInfo) && slsInfo.ValueKind == JsonValueKind.Object)
        {
            if (slsInfo.TryGetProperty("records", out var records) &&
                records.ValueKind == JsonValueKind.Array &&
                records.GetArrayLength() > 0)
            {
                // SPX returns records ordered newest-first (index 0 is latest event)
                var latest = records[0];
                string buyerDesc = GetPropString(latest, "buyer_description");
                string desc      = GetPropString(latest, "description");
                string trkName   = GetPropString(latest, "tracking_name");
                milestoneName    = GetPropString(latest, "milestone_name");

                latestSummary = FirstNonEmpty(buyerDesc, desc, trkName, milestoneName);
            }
        }

        if (string.IsNullOrWhiteSpace(latestSummary))
        {
            latestSummary = FirstNonEmpty(
                GetPropString(data, "current_status"),
                GetPropString(data, "status"),
                milestoneName);
        }

        if (string.IsNullOrWhiteSpace(latestSummary))
            return null;

        string combined = string.IsNullOrWhiteSpace(milestoneName)
            ? latestSummary
            : $"{milestoneName}: {latestSummary}";

        var (status, isFinal) = ShopeeStatusMapper.ClassifyStatus(combined);
        return new CarrierTrackingLookupResult(true, status, isFinal, combined, "SPX");
    }

    private static string GetPropString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? string.Empty)
            : string.Empty;

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
}

/// <summary>
/// Extensible GiaoHangNhanh (GHN) adapter supporting GHN v2 shipping-order detail API.
/// </summary>
public sealed class GhnTrackingAdapter(IConfiguration? config = null) : ICarrierTrackingAdapter
{
    public string CarrierCode => "GHN";

    public bool CanHandle(string carrierCode, string trackingNumber)
        => string.Equals(carrierCode, "GHN", StringComparison.OrdinalIgnoreCase)
        || (trackingNumber.StartsWith('G') && trackingNumber.Length >= 8);

    public async Task<CarrierTrackingLookupResult?> QueryAsync(
        string trackingNumber, HttpClient http, CancellationToken ct)
    {
        string? token = config?["ShopeeOrders:GhnApiToken"];
        string endpoint = config?["ShopeeOrders:GhnEndpoint"]
            ?? "https://online-gateway.ghn.vn/shiip/public-api/v2/shipping-order/detail";

        if (string.IsNullOrWhiteSpace(token))
            return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("Token", token);
        req.Content = new StringContent(
            JsonSerializer.Serialize(new { order_code = trackingNumber.Trim() }),
            Encoding.UTF8,
            "application/json");

        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        string ghnStatus = data.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
            ? (st.GetString() ?? string.Empty)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(ghnStatus)) return null;

        var mapped = MapGhnStatusCode(ghnStatus);
        return new CarrierTrackingLookupResult(true, mapped.Status, mapped.IsFinal, $"GHN: {ghnStatus}", "GHN");
    }

    public static (ShopeeOrderStatus Status, bool IsFinal) MapGhnStatusCode(string ghnCode) =>
        ghnCode.Trim().ToLowerInvariant() switch
        {
            "delivered" => (ShopeeOrderStatus.ConfirmedCompleted, true),
            "cancel" or "returned" or "return" or "returning" or "return_transporting"
                or "return_sorting" or "return_fail" or "delivery_fail" or "damage" or "lost"
                => (ShopeeOrderStatus.CancelledOrFailed, true),
            _ => (ShopeeOrderStatus.InTransit, false)
        };
}

/// <summary>
/// Extensible J&amp;T Express Vietnam adapter (84xxxxxxxxxx waybills).
/// </summary>
public sealed class JtExpressTrackingAdapter(IConfiguration? config = null) : ICarrierTrackingAdapter
{
    public string CarrierCode => "JT";

    public bool CanHandle(string carrierCode, string trackingNumber)
        => string.Equals(carrierCode, "JT", StringComparison.OrdinalIgnoreCase)
        || (trackingNumber.StartsWith("84", StringComparison.Ordinal) && trackingNumber.Length >= 11 && trackingNumber.All(char.IsDigit));

    public async Task<CarrierTrackingLookupResult?> QueryAsync(
        string trackingNumber, HttpClient http, CancellationToken ct)
    {
        string? endpointTemplate = config?["ShopeeOrders:JtTrackingUrlTemplate"];
        if (string.IsNullOrWhiteSpace(endpointTemplate))
            return null;

        string url = endpointTemplate.Replace("{tn}", Uri.EscapeDataString(trackingNumber.Trim()), StringComparison.OrdinalIgnoreCase);
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string statusText = root.TryGetProperty("statusText", out var st) && st.ValueKind == JsonValueKind.String
            ? (st.GetString() ?? string.Empty)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(statusText)) return null;

        var (status, isFinal) = ShopeeStatusMapper.ClassifyStatus(statusText);
        return new CarrierTrackingLookupResult(true, status, isFinal, $"J&T: {statusText}", "JT");
    }
}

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

/// <summary>
/// Background worker executing:
///   1. Zero-App Carrier API polling for non-final orders with <c>TrackingNumber</c>.
///   2. Scheduled GMT+7 window UI/OCR screen inspection via <c>DeviceActor</c> / ADB for
///      non-final orders that do not yet have a <c>TrackingNumber</c>.
/// </summary>
public sealed partial class OrderTrackingBackgroundService : BackgroundService
{
    [GeneratedRegex(@"\b(SPXVN[A-Z0-9]+|G[A-Z0-9]{7,}|84\d{9,}|VN\d+[A-Z0-9]*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedTrackingRegex();

    private readonly IServiceScopeFactory                    _scopeFactory;
    private readonly CarrierTrackingClient                   _carrierClient;
    private readonly DeviceActorSupervisor                   _supervisor;
    private readonly IHubContext<TelemetryHub>?              _hub;
    private readonly ILogger<OrderTrackingBackgroundService> _log;
    private readonly int[]                                   _scheduledHoursGmt7;
    private readonly TimeSpan                                _pollInterval;

    private string _lastUiSweepWindowKey = string.Empty;

    public OrderTrackingBackgroundService(
        IServiceScopeFactory                    scopeFactory,
        CarrierTrackingClient                   carrierClient,
        DeviceActorSupervisor                   supervisor,
        ILogger<OrderTrackingBackgroundService> log,
        IConfiguration?                         config = null,
        IHubContext<TelemetryHub>?              hub    = null)
    {
        _scopeFactory  = scopeFactory;
        _carrierClient = carrierClient;
        _supervisor    = supervisor;
        _log           = log;
        _hub           = hub;

        int pollMins = Math.Max(1, config?.GetValue<int>("ShopeeOrders:CarrierPollMinutes", 10) ?? 10);
        _pollInterval = TimeSpan.FromMinutes(pollMins);

        var configuredHours = config?.GetSection("ShopeeOrders:UiCheckHoursGmt7").Get<int[]>();
        _scheduledHoursGmt7 = configuredHours is { Length: > 0 } ? configuredHours : [9, 14, 20];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
                await RefreshActiveCarrierTrackingAsync(stoppingToken);

                var vnNow = VietnamTimeHelper.NowInVietnam();
                string windowKey = $"{vnNow:yyyy-MM-dd}-{vnNow.Hour:D2}";
                if (_scheduledHoursGmt7.Contains(vnNow.Hour) && _lastUiSweepWindowKey != windowKey)
                {
                    _lastUiSweepWindowKey = windowKey;
                    await InspectUntrackedOrdersViaDeviceUiAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[OrderTracking] Periodic sweep warning.");
            }
        }
    }

    /// <summary>
    /// Queries carrier APIs for all orders with <c>!IsFinalState &amp;&amp; TrackingNumber != null</c>.
    /// Finalized orders (<c>IsFinalState == true</c>) are strictly skipped.
    /// </summary>
    public async Task<(int CheckedCount, int UpdatedCount)> RefreshActiveCarrierTrackingAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        var activeOrders = await db.ShopeeOrders
            .Where(o => !o.IsFinalState && o.TrackingNumber != null && o.TrackingNumber != "")
            .ToListAsync(ct);

        int checkedCount = 0;
        int updatedCount = 0;

        foreach (var order in activeOrders)
        {
            if (order.IsFinalState || string.IsNullOrWhiteSpace(order.TrackingNumber))
                continue;

            checkedCount++;
            var lookup = await _carrierClient.TrackAsync(order.CarrierCode, order.TrackingNumber, ct);
            if (lookup is not { Success: true })
                continue;

            if (string.IsNullOrWhiteSpace(order.CarrierCode))
                order.CarrierCode = lookup.CarrierCode;

            var prevStatus = order.Status;
            var prevRaw    = order.RawStatusText;

            if (ShopeeStatusMapper.TryApplyStatusUpdate(order, lookup.Status, lookup.RawStatusText, DateTimeOffset.UtcNow))
            {
                if (order.Status != prevStatus || order.RawStatusText != prevRaw)
                {
                    updatedCount++;
                    if (_hub is not null)
                    {
                        await _hub.Clients.All.SendAsync(
                            TelemetryHub.ServerMethods.OnOrderUpdated,
                            OrderDtoMapper.ToDto(order),
                            ct);
                    }
                }
            }
        }

        if (checkedCount > 0)
            await db.SaveChangesAsync(ct);

        return (checkedCount, updatedCount);
    }

    /// <summary>
    /// Coordinates idle <c>DeviceActor</c> units to inspect the visible Shopee Orders UI XML
    /// for active orders that still have no <c>TrackingNumber</c> (<c>IsFinalState == false</c>).
    /// </summary>
    public async Task<int> InspectUntrackedOrdersViaDeviceUiAsync(CancellationToken ct = default)
    {
        var adb = ScrcpyControlRegistry.SharedAdb;
        if (adb is null) return 0;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        var pendingByDevice = await db.ShopeeOrders
            .Where(o => !o.IsFinalState && (o.TrackingNumber == null || o.TrackingNumber == ""))
            .ToListAsync(ct);

        if (pendingByDevice.Count == 0)
            return 0;

        int updated = 0;
        foreach (var group in pendingByDevice.GroupBy(o => o.DeviceSerial, StringComparer.OrdinalIgnoreCase))
        {
            string serial = group.Key;
            if (string.IsNullOrWhiteSpace(serial)) continue;

            // Only inspect when DeviceActor is online and Idle (never interrupt workflows or IP rotation!)
            if (!_supervisor.TryGet(serial, out var actor) || actor is null)
                continue;
            if (actor.State != DeviceLifecycleState.Idle)
                continue;

            try
            {
                string uiXml = await adb.ShellCommandAsync(
                    serial,
                    "uiautomator dump /data/local/tmp/bp_orders_ui.xml >/dev/null 2>&1 && cat /data/local/tmp/bp_orders_ui.xml; rm -f /data/local/tmp/bp_orders_ui.xml",
                    ct);

                if (string.IsNullOrWhiteSpace(uiXml))
                    continue;

                foreach (var order in group)
                {
                    if (order.IsFinalState) continue;
                    int snIdx = uiXml.IndexOf(order.OrderSn, StringComparison.OrdinalIgnoreCase);
                    if (snIdx < 0) continue;

                    // Restrict parsing strictly to the local XML card window around OrderSn so top tab labels
                    // ("Chờ xác nhận | Đang giao | Hoàn thành | Đã hủy") NEVER misclassify open orders!
                    int winStart = Math.Max(0, snIdx - 1200);
                    int winLen   = Math.Min(uiXml.Length - winStart, 2400);
                    string cardXml = uiXml.Substring(winStart, winLen);

                    var trkMatch = EmbeddedTrackingRegex().Match(cardXml);
                    if (trkMatch.Success && !string.Equals(trkMatch.Value, order.OrderSn, StringComparison.OrdinalIgnoreCase))
                    {
                        order.TrackingNumber = trkMatch.Value;
                        order.CarrierCode    = OrderCaptureCoordinator.DetectCarrierCode(trkMatch.Value);
                    }

                    // Only accept unambiguous detail-card status phrases, never short tab labels
                    if (cardXml.Contains("Giao hàng thành công", StringComparison.OrdinalIgnoreCase) ||
                        cardXml.Contains("Đơn hàng đã hoàn thành", StringComparison.OrdinalIgnoreCase))
                    {
                        var (mappedStatus, _) = ShopeeStatusMapper.ClassifyStatus("Giao hàng thành công");
                        if (ShopeeStatusMapper.TryApplyStatusUpdate(order, mappedStatus, "Giao hàng thành công", DateTimeOffset.UtcNow))
                        {
                            updated++;
                            if (_hub is not null)
                                await _hub.Clients.All.SendAsync(TelemetryHub.ServerMethods.OnOrderUpdated, OrderDtoMapper.ToDto(order), ct);
                        }
                    }
                    else if (cardXml.Contains("Đã hủy đơn hàng", StringComparison.OrdinalIgnoreCase) ||
                             cardXml.Contains("Đơn hàng đã bị hủy", StringComparison.OrdinalIgnoreCase) ||
                             cardXml.Contains("Giao hàng không thành công", StringComparison.OrdinalIgnoreCase))
                    {
                        var (mappedStatus, _) = ShopeeStatusMapper.ClassifyStatus("Đã hủy đơn hàng");
                        if (ShopeeStatusMapper.TryApplyStatusUpdate(order, mappedStatus, "Đã hủy đơn hàng", DateTimeOffset.UtcNow))
                        {
                            updated++;
                            if (_hub is not null)
                                await _hub.Clients.All.SendAsync(TelemetryHub.ServerMethods.OnOrderUpdated, OrderDtoMapper.ToDto(order), ct);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogDebug(ex, "[OrderTracking] Non-fatal UI XML check skip on {Serial}.", serial);
            }
        }

        if (updated > 0)
            await db.SaveChangesAsync(ct);

        return updated;
    }
}
