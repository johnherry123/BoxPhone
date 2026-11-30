// ===========================================================================
// BoxPhone.Application.Orders — CarrierTrackingClient & OrderTrackingBackgroundService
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
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence;

namespace BoxPhone.Application.Orders;

/// <summary>
/// Background worker executing:
///   1. Zero-App Carrier API polling for non-final orders with <c>TrackingNumber</c>.
///   2. Scheduled GMT+7 window UI/OCR screen inspection via <c>DeviceActor</c> / ADB for
///      non-final orders that do not yet have a <c>TrackingNumber</c>.
/// </summary>
public sealed partial class OrderTrackingBackgroundService : BackgroundService
{
    [GeneratedRegex(@"\b(SPXVN[A-Z0-9]+|G[A-Z0-9]{7,}|84\d{10,12}|VN\d+[A-Z0-9]*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedTrackingRegex();

    [GeneratedRegex(@"\b2\d[01]\d[0-3]\d[A-Z0-9]{8}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedOrderSnRegex();

    private readonly IServiceScopeFactory                    _scopeFactory;
    private readonly CarrierTrackingClient                   _carrierClient;
    private readonly DeviceActorSupervisor                   _supervisor;
    private readonly ITelemetryPublisher?              _telemetry;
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
        ITelemetryPublisher?              telemetry    = null)
    {
        _scopeFactory  = scopeFactory;
        _carrierClient = carrierClient;
        _supervisor    = supervisor;
        _log           = log;
        _telemetry = telemetry;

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
        var changedOrders = new List<BoxPhone.Infrastructure.Persistence.Entities.ShopeeOrderEntity>();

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

            if (ShopeeStatusMapper.TryApplyStatusUpdate(order, lookup.Status, lookup.RawStatusText, DateTimeOffset.UtcNow) &&
                (order.Status != prevStatus || order.RawStatusText != prevRaw))
            {
                changedOrders.Add(order);
            }
        }

        if (checkedCount > 0)
            await db.SaveChangesAsync(ct);

        if (_telemetry is not null)
        {
            foreach (var order in changedOrders)
                await _telemetry.PublishAsync(TelemetryEvents.OnOrderUpdated, OrderDtoMapper.ToDto(order), ct);
        }

        return (checkedCount, changedOrders.Count);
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

        var changedOrders = new List<BoxPhone.Infrastructure.Persistence.Entities.ShopeeOrderEntity>();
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

                var orderSnMatches = EmbeddedOrderSnRegex().Matches(uiXml)
                    .Cast<Match>()
                    .Select(m => (Start: m.Index, End: m.Index + m.Length, Value: m.Value))
                    .ToList();

                foreach (var order in group)
                {
                    if (order.IsFinalState) continue;
                    int snIdx = uiXml.IndexOf(order.OrderSn, StringComparison.OrdinalIgnoreCase);
                    if (snIdx < 0) continue;

                    // Bound window strictly between neighboring OrderSns so adjacent cards never bleed status/tracking
                    int winStart = Math.Max(0, snIdx - 900);
                    int winEnd   = Math.Min(uiXml.Length, snIdx + 1200);
                    foreach (var m in orderSnMatches)
                    {
                        if (string.Equals(m.Value, order.OrderSn, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (m.End <= snIdx && m.End > winStart)
                            winStart = m.End;
                        if (m.Start > snIdx && m.Start < winEnd)
                            winEnd = m.Start;
                    }
                    string cardXml = winEnd > winStart ? uiXml[winStart..winEnd] : string.Empty;
                    if (string.IsNullOrEmpty(cardXml)) continue;

                    bool mutated = false;
                    var trkMatch = EmbeddedTrackingRegex().Match(cardXml);
                    if (trkMatch.Success && !string.Equals(trkMatch.Value, order.OrderSn, StringComparison.OrdinalIgnoreCase))
                    {
                        order.TrackingNumber = trkMatch.Value;
                        order.CarrierCode    = OrderCaptureCoordinator.DetectCarrierCode(trkMatch.Value);
                        mutated = true;
                    }

                    // Only accept unambiguous detail-card status phrases, never short tab labels
                    if (cardXml.Contains("Giao hàng thành công", StringComparison.OrdinalIgnoreCase) ||
                        cardXml.Contains("Đơn hàng đã hoàn thành", StringComparison.OrdinalIgnoreCase))
                    {
                        var (mappedStatus, _) = ShopeeStatusMapper.ClassifyStatus("Giao hàng thành công");
                        if (ShopeeStatusMapper.TryApplyStatusUpdate(order, mappedStatus, "Giao hàng thành công", DateTimeOffset.UtcNow))
                            mutated = true;
                    }
                    else if (cardXml.Contains("Đã hủy đơn hàng", StringComparison.OrdinalIgnoreCase) ||
                             cardXml.Contains("Đơn hàng đã bị hủy", StringComparison.OrdinalIgnoreCase))
                    {
                        var (mappedStatus, _) = ShopeeStatusMapper.ClassifyStatus("Đã hủy đơn hàng");
                        if (ShopeeStatusMapper.TryApplyStatusUpdate(order, mappedStatus, "Đã hủy đơn hàng", DateTimeOffset.UtcNow))
                            mutated = true;
                    }

                    if (mutated)
                        changedOrders.Add(order);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogDebug(ex, "[OrderTracking] Non-fatal UI XML check skip on {Serial}.", serial);
            }
        }

        if (changedOrders.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            if (_telemetry is not null)
            {
                foreach (var order in changedOrders)
                    await _telemetry.PublishAsync(TelemetryEvents.OnOrderUpdated, OrderDtoMapper.ToDto(order), ct);
            }
        }

        return changedOrders.Count;
    }
}
