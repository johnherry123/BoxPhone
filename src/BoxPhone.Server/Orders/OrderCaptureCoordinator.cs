// ===========================================================================
// BoxPhone.Server.Orders — OrderCaptureCoordinator
//
// Listens to reverse scrcpy clipboard events from all online BoxPhones:
//   1. Shopee Order SN (^2\d[01]\d[0-3]\d[A-Z0-9]{8}$, 14 chars):
//        • Resolves DeviceEntity + ShopeeAccountEntity + ExitProxyIp.
//        • Captures JPEG proof from DecoderRegistry into wwwroot/order-proofs/{OrderSn}.jpg.
//        • Upserts into ShopeeOrders (idempotent — zero duplicate OrderSn) and broadcasts
//          SignalR OnNewOrderCaptured immediately.
//   2. Carrier Tracking Number (^(SPXVN\w+|G[A-Z0-9]{7,}|84\d{9,}|VN\d+\w*)$):
//        • Automatically attaches TrackingNumber + CarrierCode to the latest open order
//          of that device (or an explicitly selected OrderSn) and broadcasts update.
// ===========================================================================
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using BoxPhone.Runtime.Vision;
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Server.Services;
using BoxPhone.Server.SessionReset;

namespace BoxPhone.Server.Orders;

public static class VietnamTimeHelper
{
    private static readonly TimeZoneInfo VietnamTz = ResolveVietnamTimeZone();

    private static TimeZoneInfo ResolveVietnamTimeZone()
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Ho_Chi_Minh", out var iana))
            return iana;
        if (TimeZoneInfo.TryFindSystemTimeZoneById("SE Asia Standard Time", out var win))
            return win;
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "Indochina Time", "Indochina Time");
    }

    public static DateTimeOffset NowInVietnam()
        => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, VietnamTz);

    public static string ToDateKey(DateTimeOffset timestamp)
        => TimeZoneInfo.ConvertTime(timestamp, VietnamTz).ToString("yyyy-MM-dd");

    public static string GetTodayDateKey()
        => NowInVietnam().ToString("yyyy-MM-dd");

    public static string FormatVietnamDateTime(DateTimeOffset timestamp)
        => TimeZoneInfo.ConvertTime(timestamp, VietnamTz).ToString("yyyy-MM-dd HH:mm:ss");
}

public enum ClipboardCaptureKind
{
    Ignored = 0,
    OrderSn = 1,
    TrackingNumber = 2
}

public sealed record OrderCaptureOutcome(
    ClipboardCaptureKind Kind,
    bool                 IsNewOrder,
    ShopeeOrderEntity?   Order,
    string               Message);

public sealed partial class OrderCaptureCoordinator : IHostedService
{
    [GeneratedRegex(@"^2\d[01]\d[0-3]\d[A-Z0-9]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShopeeOrderSnPattern();

    [GeneratedRegex(@"^(SPXVN\w+|G[A-Z0-9]{7,}|84\d{9,}|VN\d+\w*)$", RegexOptions.CultureInvariant)]
    private static partial Regex CarrierTrackingPattern();

    private readonly IServiceScopeFactory             _scopeFactory;
    private readonly DeviceActorSupervisor            _supervisor;
    private readonly IHubContext<TelemetryHub>?       _hub;
    private readonly IWebHostEnvironment?             _env;
    private readonly ILogger<OrderCaptureCoordinator> _log;

    private readonly SemaphoreSlim _dbWriteGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _recentOrderBySerial = new(StringComparer.OrdinalIgnoreCase);

    public OrderCaptureCoordinator(
        IServiceScopeFactory             scopeFactory,
        DeviceActorSupervisor            supervisor,
        ILogger<OrderCaptureCoordinator> log,
        IHubContext<TelemetryHub>?       hub = null,
        IWebHostEnvironment?             env = null)
    {
        _scopeFactory = scopeFactory;
        _supervisor   = supervisor;
        _log          = log;
        _hub          = hub;
        _env          = env;
    }

    public static bool IsShopeeOrderSn(string? text)
        => !string.IsNullOrWhiteSpace(text) && ShopeeOrderSnPattern().IsMatch(text.Trim());

    public static bool IsCarrierTrackingNumber(string? text)
        => !string.IsNullOrWhiteSpace(text) && CarrierTrackingPattern().IsMatch(text.Trim());

    public static string DetectCarrierCode(string trackingNumber)
    {
        string tn = trackingNumber.Trim().ToUpperInvariant();
        if (tn.StartsWith("SPXVN", StringComparison.Ordinal) || tn.StartsWith("VN", StringComparison.Ordinal))
            return "SPX";
        if (tn.StartsWith("VTP", StringComparison.Ordinal))
            return "VTP";
        if (tn.StartsWith('G'))
            return "GHN";
        if (tn.StartsWith("84", StringComparison.Ordinal) && tn.All(char.IsDigit))
            return "JT";
        return "OTHER";
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ScrcpyControlRegistry.OnClipboardReceived += HandleClipboardEventFireAndForget;
        _log.LogInformation("[OrderCapture] Listening for reverse scrcpy clipboard events.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        ScrcpyControlRegistry.OnClipboardReceived -= HandleClipboardEventFireAndForget;
        return Task.CompletedTask;
    }

    private void HandleClipboardEventFireAndForget(string serial, string clipboardText)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ProcessClipboardAsync(serial, clipboardText, targetOrderSn: null, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[OrderCapture] Error handling clipboard from {Serial}.", serial);
            }
        });
    }

    /// <summary>
    /// Processes clipboard text copied on a device, matching either a 14-char Shopee Order SN
    /// or a carrier tracking number, persisting idempotently to SQLite, and pushing SignalR telemetry.
    /// </summary>
    public async Task<OrderCaptureOutcome> ProcessClipboardAsync(
        string            serial,
        string            rawText,
        string?           targetOrderSn = null,
        CancellationToken ct            = default)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return new OrderCaptureOutcome(ClipboardCaptureKind.Ignored, false, null, "Clipboard rỗng.");

        string candidate = NormalizeClipboardToken(rawText);

        if (IsShopeeOrderSn(candidate))
            return await UpsertOrderSnAsync(serial, candidate, ct);

        if (IsCarrierTrackingNumber(candidate))
            return await AttachTrackingNumberAsync(serial, candidate, targetOrderSn, ct);

        return new OrderCaptureOutcome(ClipboardCaptureKind.Ignored, false, null, "Không phải mã đơn hoặc mã vận đơn.");
    }

    private static string NormalizeClipboardToken(string raw)
    {
        string trimmed = raw.Trim();
        // Also support Shopee's "Mã đơn hàng: 261126ABCD1234" if user copied full label line
        int colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx >= 0 && colonIdx + 1 < trimmed.Length)
        {
            string tail = trimmed[(colonIdx + 1)..].Trim();
            if (IsShopeeOrderSn(tail) || IsCarrierTrackingNumber(tail))
                return tail;
        }
        return trimmed;
    }

    private async Task<OrderCaptureOutcome> UpsertOrderSnAsync(string serial, string orderSn, CancellationToken ct)
    {
        // Capture proof image outside the DB write lock so video/disk I/O never blocks SQLite
        string? proofPath = await TryCaptureOrderProofJpegAsync(serial, orderSn, ct);
        var now = DateTimeOffset.UtcNow;

        ShopeeOrderEntity entity;
        bool isNew = false;
        bool shouldAutoResetSession = false;
        string? autoResetTemplateId = null;

        await _dbWriteGate.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

            var dev = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Serial == serial, ct);
            var acc = await db.ShopeeAccounts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.AssignedDeviceSerial == serial, ct);

            if (dev is not null)
            {
                autoResetTemplateId = dev.ApprovedTemplateId;
                shouldAutoResetSession = dev.AutoResetAfterOrderCaptured;
                if (!shouldAutoResetSession)
                {
                    string tplId = !string.IsNullOrWhiteSpace(dev.ApprovedTemplateId)
                        ? dev.ApprovedTemplateId!
                        : DeviceSessionResetOrchestrator.DefaultApprovedTemplateId;
                    var tpl = await db.ApprovedProfileTemplates.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.Id == tplId && t.IsApproved, ct);
                    if (tpl?.AutoResetAfterOrderCaptured == true)
                        shouldAutoResetSession = true;
                }
            }

            string liveIp = string.Empty;
            if (_supervisor.TryGet(serial, out var actor) && actor is not null)
                liveIp = actor.GetSnapshot().CurrentProxyIp;
            if (string.IsNullOrWhiteSpace(liveIp) || liveIp == "0.0.0.0")
                liveIp = dev?.LastKnownIp ?? string.Empty;

            string accountUsername = acc?.Username ?? string.Empty;

            var existing = await db.ShopeeOrders.FindAsync([orderSn], ct);
            if (existing is null)
            {
                isNew = true;
                entity = new ShopeeOrderEntity
                {
                    OrderSn           = orderSn,
                    DeviceSerial      = serial,
                    AccountUsername   = accountUsername,
                    ExitProxyIp       = liveIp,
                    OrderDateKey      = VietnamTimeHelper.ToDateKey(now),
                    Status            = ShopeeOrderStatus.InTransit,
                    RawStatusText     = "Đang xác nhận / Chuẩn bị hàng",
                    IsFinalState      = false,
                    SyncedToT3        = false,
                    T3ReconcileStatus = "Pending",
                    ProofImagePath    = proofPath,
                    CreatedUtc        = now,
                    LastCheckedUtc    = now
                };
                db.ShopeeOrders.Add(entity);
            }
            else
            {
                entity = existing;
                if (string.IsNullOrWhiteSpace(entity.DeviceSerial))
                    entity.DeviceSerial = serial;
                if (string.IsNullOrWhiteSpace(entity.AccountUsername) && !string.IsNullOrWhiteSpace(accountUsername))
                    entity.AccountUsername = accountUsername;
                if (string.IsNullOrWhiteSpace(entity.ExitProxyIp) && !string.IsNullOrWhiteSpace(liveIp))
                    entity.ExitProxyIp = liveIp;
                if (string.IsNullOrWhiteSpace(entity.ProofImagePath) && !string.IsNullOrWhiteSpace(proofPath))
                    entity.ProofImagePath = proofPath;
                if (!entity.IsFinalState)
                    entity.LastCheckedUtc = now;
            }

            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _dbWriteGate.Release();
        }

        _recentOrderBySerial[serial] = orderSn;

        if (_hub is not null)
        {
            await _hub.Clients.All.SendAsync(
                TelemetryHub.ServerMethods.OnNewOrderCaptured,
                OrderDtoMapper.ToDto(entity),
                ct);
        }

        _log.LogInformation(
            "[OrderCapture] {Mode} Shopee order {OrderSn} on {Serial} (account='{Acc}', ip='{Ip}').",
            isNew ? "Captured NEW" : "Updated existing", orderSn, serial, entity.AccountUsername, entity.ExitProxyIp);

        if (isNew && shouldAutoResetSession && !string.Equals(serial, "MANUAL", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var resetScope = _scopeFactory.CreateScope();
                    var orchestrator = resetScope.ServiceProvider.GetService<DeviceSessionResetOrchestrator>();
                    if (orchestrator is not null)
                    {
                        _log.LogInformation("[OrderCapture] AutoResetAfterOrderCaptured triggered for {Serial} after {OrderSn}.", serial, orderSn);
                        await orchestrator.ExecuteResetAsync(
                            serial,
                            new SessionResetRequest(TemplateId: autoResetTemplateId, TriggerSource: "AutoAfterOrder"),
                            CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "[OrderCapture] AutoResetAfterOrderCaptured background error on {Serial}.", serial);
                }
            }, CancellationToken.None);
        }

        return new OrderCaptureOutcome(
            ClipboardCaptureKind.OrderSn,
            isNew,
            entity,
            isNew ? $"Đã bắt mã đơn mới: {orderSn}" : $"Mã đơn {orderSn} đã tồn tại — cập nhật thông tin.");
    }

    private async Task<OrderCaptureOutcome> AttachTrackingNumberAsync(
        string serial, string trackingNumber, string? preferredOrderSn, CancellationToken ct)
    {
        string carrier = DetectCarrierCode(trackingNumber);
        var now = DateTimeOffset.UtcNow;
        ShopeeOrderEntity? target = null;

        await _dbWriteGate.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

            string? candidateSn = !string.IsNullOrWhiteSpace(preferredOrderSn)
                ? preferredOrderSn.Trim()
                : (_recentOrderBySerial.TryGetValue(serial, out var recent) ? recent : null);

            if (!string.IsNullOrWhiteSpace(candidateSn))
            {
                var exact = await db.ShopeeOrders.FindAsync([candidateSn], ct);
                if (exact is not null && !exact.IsFinalState)
                    target = exact;
            }

            if (target is null)
            {
                var openOrders = await db.ShopeeOrders
                    .Where(o => o.DeviceSerial == serial && !o.IsFinalState)
                    .ToListAsync(ct);

                target = openOrders
                    .OrderByDescending(o => string.IsNullOrEmpty(o.TrackingNumber))
                    .ThenByDescending(o => o.CreatedUtc)
                    .FirstOrDefault();
            }

            if (target is null)
            {
                return new OrderCaptureOutcome(
                    ClipboardCaptureKind.TrackingNumber,
                    false,
                    null,
                    $"Đã nhận mã vận đơn {trackingNumber} ({carrier}) nhưng máy {serial} chưa có đơn mở để gắn.");
            }

            target.TrackingNumber = trackingNumber;
            target.CarrierCode    = carrier;
            target.LastCheckedUtc = now;
            if (string.IsNullOrWhiteSpace(target.RawStatusText) ||
                target.RawStatusText == "Đang xác nhận / Chuẩn bị hàng")
            {
                target.RawStatusText = $"Đã gắn mã vận đơn {carrier}: {trackingNumber}";
            }

            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _dbWriteGate.Release();
        }

        if (_hub is not null)
        {
            await _hub.Clients.All.SendAsync(
                TelemetryHub.ServerMethods.OnOrderUpdated,
                OrderDtoMapper.ToDto(target),
                ct);
        }

        _log.LogInformation(
            "[OrderCapture] Attached tracking {Tracking} ({Carrier}) -> Order {OrderSn} on {Serial}.",
            trackingNumber, carrier, target.OrderSn, serial);

        return new OrderCaptureOutcome(
            ClipboardCaptureKind.TrackingNumber,
            false,
            target,
            $"Đã gắn vận đơn {trackingNumber} ({carrier}) vào đơn {target.OrderSn}.");
    }

    private async Task<string?> TryCaptureOrderProofJpegAsync(string serial, string orderSn, CancellationToken ct)
    {
        try
        {
            byte[]? jpgBytes = null;

            if (DecoderRegistry.TryGet(serial, out var decoder) && decoder is not null)
                jpgBytes = decoder.TryEncodeLatestJpeg(quality: 84);

            if (jpgBytes is null && ScrcpyControlRegistry.SharedAdb is { } adb)
            {
                try
                {
                    using var capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    capCts.CancelAfter(8_000);
                    byte[] png = await adb.ExecBinaryCommandAsync(serial, "screencap -p", capCts.Token);
                    jpgBytes = H264FrameDecoder.ConvertPngToJpeg(png, quality: 84);
                }
                catch { }
            }

            if (jpgBytes is not { Length: > 0 })
                return null;

            string? webRoot = _env?.WebRootPath;
            if (string.IsNullOrWhiteSpace(webRoot))
                webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");

            string dir = Path.Combine(webRoot, "order-proofs");
            Directory.CreateDirectory(dir);

            string safeFile = $"{orderSn}.jpg";
            string fullPath = Path.Combine(dir, safeFile);
            await File.WriteAllBytesAsync(fullPath, jpgBytes, ct);
            return $"/order-proofs/{safeFile}";
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[OrderCapture] Non-fatal proof screenshot skip for {OrderSn}.", orderSn);
            return null;
        }
    }
}

public static class OrderDtoMapper
{
    public static string GetVietnameseStatusLabel(ShopeeOrderStatus status) => status switch
    {
        ShopeeOrderStatus.ConfirmedCompleted => "Hoàn thành (Giao thành công)",
        ShopeeOrderStatus.CancelledOrFailed  => "Đã hủy / Giao thất bại",
        _                                    => "Đang vận chuyển / Chờ xử lý"
    };

    public static object ToDto(ShopeeOrderEntity o) => new
    {
        orderSn           = o.OrderSn,
        trackingNumber    = o.TrackingNumber,
        carrierCode       = o.CarrierCode,
        deviceSerial      = o.DeviceSerial,
        accountUsername   = o.AccountUsername,
        exitProxyIp       = o.ExitProxyIp,
        orderDateKey      = o.OrderDateKey,
        status            = o.Status.ToString(),
        statusLabel       = GetVietnameseStatusLabel(o.Status),
        rawStatusText     = o.RawStatusText,
        isFinalState      = o.IsFinalState,
        syncedToT3        = o.SyncedToT3,
        t3ReconcileStatus = o.T3ReconcileStatus,
        t3ReconcileNote   = o.T3ReconcileNote,
        proofImagePath    = o.ProofImagePath,
        createdUtc        = o.CreatedUtc,
        lastCheckedUtc    = o.LastCheckedUtc,
        lastCheckedVn     = VietnamTimeHelper.FormatVietnamDateTime(o.LastCheckedUtc)
    };
}
