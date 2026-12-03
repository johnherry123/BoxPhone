// ===========================================================================
// BoxPhone.Application.Orders — OrderExportAndT3Service
//
// 1. Professional 2-Sheet Excel (.xlsx) Generator using ClosedXML:
//      • Sheet 1: DanhSachDonHang (Full order rows with 3-group Vietnamese status)
//      • Sheet 2: TongHopNgay     (Daily KPI summary + per-Device/Account breakdown)
// 2. Third-Party (T3) Reconciliation Push:
//      • Telegram Bot API multipart sendDocument (.xlsx attachment + KPI caption)
//      • Partner T3 Webhook JSON signed with HMAC-SHA256 (X-BoxPhone-Signature-256)
//      • Marks exported orders SyncedToT3 = true in SQLite
// ===========================================================================
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

public sealed record T3SyncOutcome(
    bool   Success,
    string DateKey,
    int    OrderCount,
    bool   TelegramSent,
    bool   WebhookSent,
    string SignatureSha256,
    string Message,
    string DeliveryId                  = "",
    string DeliveryStatus              = T3Statuses.NotConfigured,
    string InternalReconciliationState = T3Statuses.Pending,
    bool   ExternalChannelConfigured   = false);

public sealed record OrderExportMetadata(
    bool    IsFiltered,
    string? SerialFilter  = null,
    string? AccountFilter = null,
    string? StatusFilter  = null,
    string? SearchFilter  = null);

public class OrderExcelAndT3Service
{
    private static readonly SocketsHttpHandler SharedT3Handler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer  = 16
    };
    private static readonly HttpClient SharedHttp = new(SharedT3Handler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly IServiceScopeFactory            _scopeFactory;
    private readonly IConfiguration?                 _config;
    private readonly HttpClient                      _http;
    private readonly ILogger<OrderExcelAndT3Service> _log;

    public OrderExcelAndT3Service(
        IServiceScopeFactory            scopeFactory,
        ILogger<OrderExcelAndT3Service> log,
        IConfiguration?                 config = null,
        HttpClient?                     http   = null)
    {
        _scopeFactory = scopeFactory;
        _log          = log;
        _config       = config;
        _http         = http ?? SharedHttp;
    }

    /// <summary>
    /// Computes lowercase hex HMAC-SHA256 signature for T3 webhook payloads.
    /// </summary>
    public static string ComputeHmacSha256Hex(string secret, ReadOnlySpan<byte> payload)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret ?? string.Empty);
        byte[] mac      = HMACSHA256.HashData(keyBytes, payload);
        return Convert.ToHexStringLower(mac);
    }

    /// <summary>
    /// Builds a formatted 2-sheet <c>.xlsx</c> workbook (<c>DanhSachDonHang</c> + <c>TongHopNgay</c>)
    /// in memory and returns the raw Excel bytes.
    /// </summary>
    public byte[] BuildExcelWorkbookBytes(
        IReadOnlyList<ShopeeOrderEntity>           orders,
        string                                     dateKey,
        IReadOnlyDictionary<string, string>?       deviceDisplayNames = null,
        OrderExportMetadata?                       metadata           = null)
    {
        using var wb = new XLWorkbook();

        // =====================================================================
        // Sheet 1: DanhSachDonHang
        // =====================================================================
        var ws1 = wb.Worksheets.Add("DanhSachDonHang");

        string[] headers1 =
        [
            "STT",
            "Mã Đơn Hàng",
            "Mã Vận Đơn",
            "ĐVVC",
            "Ngày Đặt",
            "Thiết Bị (Serial)",
            "Tài Khoản Shopee",
            "IP Đặt Đơn",
            "Trạng Thái",
            "Chi Tiết Trạng Thái",
            "Cập Nhật Cuối (GMT+7)",
            "Đối Soát T3"
        ];

        for (int col = 0; col < headers1.Length; col++)
        {
            var cell = ws1.Cell(1, col + 1);
            cell.Value = headers1[col];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#312E81");
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        }
        ws1.Row(1).Height = 24;

        for (int i = 0; i < orders.Count; i++)
        {
            var o   = orders[i];
            int row = i + 2;

            string devLabel = o.DeviceSerial;
            if (deviceDisplayNames is not null &&
                deviceDisplayNames.TryGetValue(o.DeviceSerial, out string? friendly) &&
                !string.IsNullOrWhiteSpace(friendly) &&
                !string.Equals(friendly, o.DeviceSerial, StringComparison.OrdinalIgnoreCase))
            {
                devLabel = $"{friendly} ({o.DeviceSerial})";
            }

            string vnStatus = OrderDtoMapper.GetVietnameseStatusLabel(o.Status);
            string rawNote  = !string.IsNullOrWhiteSpace(o.T3ReconcileNote) ? o.T3ReconcileNote : o.T3ReconcileStatus;
            string t3Text = o.T3DeliveryState switch
            {
                T3Statuses.Delivered => $"Đã gửi T3 ({(string.IsNullOrWhiteSpace(rawNote) ? "Delivered" : rawNote)})",
                T3Statuses.Failed    => $"Gửi T3 lỗi ({(string.IsNullOrWhiteSpace(rawNote) ? "Failed" : rawNote)})",
                _                    => string.IsNullOrWhiteSpace(rawNote)
                    ? (o.SyncedToT3 ? "Đã gửi T3 (Delivered)" : "Chưa cấu hình / Chờ gửi T3")
                    : rawNote
            };

            ws1.Cell(row, 1).Value  = i + 1;
            ws1.Cell(row, 2).Value  = o.OrderSn;
            ws1.Cell(row, 3).Value  = string.IsNullOrWhiteSpace(o.TrackingNumber) ? "—" : o.TrackingNumber;
            ws1.Cell(row, 4).Value  = string.IsNullOrWhiteSpace(o.CarrierCode) ? "—" : o.CarrierCode;
            ws1.Cell(row, 5).Value  = o.OrderDateKey;
            ws1.Cell(row, 6).Value  = devLabel;
            ws1.Cell(row, 7).Value  = string.IsNullOrWhiteSpace(o.AccountUsername) ? "—" : o.AccountUsername;
            ws1.Cell(row, 8).Value  = string.IsNullOrWhiteSpace(o.ExitProxyIp) ? "—" : o.ExitProxyIp;
            ws1.Cell(row, 9).Value  = vnStatus;
            ws1.Cell(row, 10).Value = o.RawStatusText;
            ws1.Cell(row, 11).Value = VietnamTimeHelper.FormatVietnamDateTime(o.LastCheckedUtc);
            ws1.Cell(row, 12).Value = t3Text;

            var statusCell = ws1.Cell(row, 9);
            statusCell.Style.Font.Bold = true;
            switch (o.Status)
            {
                case ShopeeOrderStatus.ConfirmedCompleted:
                    statusCell.Style.Font.FontColor = XLColor.FromHtml("#065F46");
                    statusCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#D1FAE5");
                    break;
                case ShopeeOrderStatus.CancelledOrFailed:
                    statusCell.Style.Font.FontColor = XLColor.FromHtml("#991B1B");
                    statusCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
                    break;
                default:
                    statusCell.Style.Font.FontColor = XLColor.FromHtml("#92400E");
                    statusCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF3C7");
                    break;
            }
        }

        if (orders.Count > 0)
            ws1.Range(1, 1, orders.Count + 1, headers1.Length).SetAutoFilter();
        ws1.Columns(1, headers1.Length).AdjustToContents(1, Math.Min(orders.Count + 1, 200), 8, 52);

        // =====================================================================
        // Sheet 2: TongHopTheoMay_TaiKhoan
        // =====================================================================
        var ws2 = wb.Worksheets.Add("TongHopTheoMay_TaiKhoan");

        int totalOrders     = orders.Count;
        int completedOrders = orders.Count(o => o.Status == ShopeeOrderStatus.ConfirmedCompleted);
        int transitOrders   = orders.Count(o => o.Status == ShopeeOrderStatus.InTransit);
        int cancelledOrders = orders.Count(o => o.Status == ShopeeOrderStatus.CancelledOrFailed);

        ws2.Cell(1, 1).Value = $"BÁO CÁO ĐỐI SOÁT ĐƠN HÀNG SHOPEE NGÀY {dateKey}";
        ws2.Cell(1, 1).Style.Font.Bold = true;
        ws2.Cell(1, 1).Style.Font.FontSize = 13;

        ws2.Cell(3, 1).Value = "Tổng đơn trong ngày";
        ws2.Cell(3, 2).Value = totalOrders;
        ws2.Cell(4, 1).Value = "Hoàn thành (Giao thành công)";
        ws2.Cell(4, 2).Value = completedOrders;
        ws2.Cell(5, 1).Value = "Đang vận chuyển / Chờ xử lý";
        ws2.Cell(5, 2).Value = transitOrders;
        ws2.Cell(6, 1).Value = "Đã hủy / Giao thất bại";
        ws2.Cell(6, 2).Value = cancelledOrders;
        ws2.Range(3, 1, 6, 1).Style.Font.Bold = true;

        var effectiveMeta = metadata ?? new OrderExportMetadata(IsFiltered: false);
        ws2.Cell(3, 4).Value = "Chế độ xuất";
        ws2.Cell(3, 5).Value = effectiveMeta.IsFiltered ? "Theo bộ lọc (Filtered)" : "Toàn bộ ngày (Full Daily)";
        ws2.Cell(4, 4).Value = "Lọc Thiết bị (Serial)";
        ws2.Cell(4, 5).Value = string.IsNullOrWhiteSpace(effectiveMeta.SerialFilter) ? "Tất cả" : effectiveMeta.SerialFilter;
        ws2.Cell(5, 4).Value = "Lọc Tài khoản";
        ws2.Cell(5, 5).Value = string.IsNullOrWhiteSpace(effectiveMeta.AccountFilter) ? "Tất cả" : effectiveMeta.AccountFilter;
        ws2.Cell(6, 4).Value = "Lọc Trạng thái / Từ khóa";
        ws2.Cell(6, 5).Value = $"{(string.IsNullOrWhiteSpace(effectiveMeta.StatusFilter) ? "Tất cả" : effectiveMeta.StatusFilter)} | {(string.IsNullOrWhiteSpace(effectiveMeta.SearchFilter) ? "Không" : effectiveMeta.SearchFilter)}";
        ws2.Range(3, 4, 6, 4).Style.Font.Bold = true;

        string[] headers2 =
        [
            "Thiết Bị (Serial)",
            "Tên Gợi Nhớ",
            "Tài Khoản Shopee",
            "Tổng Đơn",
            "Hoàn Thành",
            "Đang Vận Chuyển",
            "Đã Hủy / Lỗi",
            "Đã Đồng Bộ T3"
        ];

        const int tableStartRow = 8;
        for (int col = 0; col < headers2.Length; col++)
        {
            var cell = ws2.Cell(tableStartRow, col + 1);
            cell.Value = headers2[col];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#065F46");
        }

        var grouped = orders
            .GroupBy(o => (Serial: o.DeviceSerial ?? string.Empty, Account: o.AccountUsername ?? string.Empty))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.Serial)
            .ToList();

        for (int gIdx = 0; gIdx < grouped.Count; gIdx++)
        {
            var g   = grouped[gIdx];
            int row = tableStartRow + 1 + gIdx;

            string friendly = g.Key.Serial;
            if (deviceDisplayNames is not null &&
                deviceDisplayNames.TryGetValue(g.Key.Serial, out string? fn) &&
                !string.IsNullOrWhiteSpace(fn))
            {
                friendly = fn;
            }

            ws2.Cell(row, 1).Value = string.IsNullOrWhiteSpace(g.Key.Serial) ? "—" : g.Key.Serial;
            ws2.Cell(row, 2).Value = string.IsNullOrWhiteSpace(friendly) ? "—" : friendly;
            ws2.Cell(row, 3).Value = string.IsNullOrWhiteSpace(g.Key.Account) ? "—" : g.Key.Account;
            ws2.Cell(row, 4).Value = g.Count();
            ws2.Cell(row, 5).Value = g.Count(x => x.Status == ShopeeOrderStatus.ConfirmedCompleted);
            ws2.Cell(row, 6).Value = g.Count(x => x.Status == ShopeeOrderStatus.InTransit);
            ws2.Cell(row, 7).Value = g.Count(x => x.Status == ShopeeOrderStatus.CancelledOrFailed);
            ws2.Cell(row, 8).Value = g.Count(x => x.SyncedToT3);
        }

        ws2.Columns(1, headers2.Length).AdjustToContents(1, Math.Max(tableStartRow + grouped.Count, 10), 12, 42);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public Task<byte[]> ExportDateExcelFromDbAsync(string dateKey, CancellationToken ct = default)
        => ExportFilteredExcelFromDbAsync(new OrderQueryFilter(dateKey), isFilteredScope: false, ct);

    public async Task<byte[]> ExportFilteredExcelFromDbAsync(
        OrderQueryFilter  filter,
        bool              isFilteredScope,
        CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        var query = OrderQuerySupport.BuildFilteredQuery(db.ShopeeOrders.AsNoTracking(), filter, includeStatusAndSearch: true);
        var orders = await OrderQuerySupport.ApplySorting(query, filter.SortBy, filter.SortDesc).ToListAsync(ct);

        var names = await db.Devices.AsNoTracking()
            .ToDictionaryAsync(
                d => d.Serial,
                d => d.DisplayName ?? d.Model ?? d.Serial,
                StringComparer.OrdinalIgnoreCase,
                ct);

        var metadata = new OrderExportMetadata(
            IsFiltered:    isFilteredScope || filter.HasUserSubFilters,
            SerialFilter:  filter.DeviceSerial,
            AccountFilter: filter.AccountUsername,
            StatusFilter:  filter.Status?.ToString(),
            SearchFilter:  filter.Search);

        return BuildExcelWorkbookBytes(orders, filter.DateKey, names, metadata);
    }

    /// <summary>
    /// Pushes daily Excel + HMAC-SHA256 signed JSON report to Telegram Bot API and/or Partner T3 Webhook,
    /// tracks separate internal vs external delivery status, and records a durable T3 delivery audit entry.
    /// </summary>
    public async Task<T3SyncOutcome> SendDailyReportToT3Async(
        string  dateKey,
        string? webhookUrlOverride    = null,
        string? webhookSecretOverride = null,
        string? telegramTokenOverride = null,
        string? telegramChatOverride  = null,
        CancellationToken ct          = default,
        string? triggeredBy           = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        var orders = await OrderQuerySupport.ApplySorting(
                db.ShopeeOrders.Where(o => o.OrderDateKey == dateKey),
                "createdUtc",
                descending: true)
            .ToListAsync(ct);

        var names = await db.Devices.AsNoTracking()
            .ToDictionaryAsync(
                d => d.Serial,
                d => d.DisplayName ?? d.Model ?? d.Serial,
                StringComparer.OrdinalIgnoreCase,
                ct);

        byte[] xlsxBytes = BuildExcelWorkbookBytes(orders, dateKey, names);

        int total     = orders.Count;
        int completed = orders.Count(o => o.Status == ShopeeOrderStatus.ConfirmedCompleted);
        int transit   = orders.Count(o => o.Status == ShopeeOrderStatus.InTransit);
        int cancelled = orders.Count(o => o.Status == ShopeeOrderStatus.CancelledOrFailed);

        string? tgToken    = FirstNonEmpty(telegramTokenOverride, _config?["T3Integration:TelegramBotToken"]);
        string? tgChatId   = FirstNonEmpty(telegramChatOverride,  _config?["T3Integration:TelegramChatId"]);
        string? hookUrl    = FirstNonEmpty(webhookUrlOverride,    _config?["T3Integration:WebhookUrl"]);
        string? hookSecret = FirstNonEmpty(webhookSecretOverride, _config?["T3Integration:WebhookSecret"]);
        bool hasSafeHookSecret = !string.IsNullOrWhiteSpace(hookSecret)
            && !hookSecret.Contains("CHANGE_THIS", StringComparison.OrdinalIgnoreCase)
            && !hookSecret.Contains("boxphone-t3-default", StringComparison.OrdinalIgnoreCase);

        string deliveryId = Guid.NewGuid().ToString("N");
        var sentAtUtc     = DateTimeOffset.UtcNow;

        var webhookPayload = new
        {
            deliveryId,
            sentAtUtc,
            reportDate   = dateKey,
            generatedUtc = sentAtUtc,
            summary      = new { total, completed, inTransit = transit, cancelledOrFailed = cancelled },
            orders       = orders.Select(OrderDtoMapper.ToDto).ToList()
        };

        byte[] jsonBytes    = JsonSerializer.SerializeToUtf8Bytes(webhookPayload);
        string signatureHex = hasSafeHookSecret ? ComputeHmacSha256Hex(hookSecret!, jsonBytes) : string.Empty;

        bool telegramSent       = false;
        bool webhookSent        = false;
        int? webhookHttpStatus  = null;
        var errors              = new List<string>();

        // 1. Telegram Bot API sendDocument
        if (!string.IsNullOrWhiteSpace(tgToken) && !string.IsNullOrWhiteSpace(tgChatId))
        {
            if (!SecurityValidation.IsValidTelegramBotToken(tgToken))
            {
                _log.LogError("[T3Sync] Refusing Telegram push due to invalid TelegramBotToken format.");
                errors.Add("Telegram: Token Bot không đúng định dạng.");
            }
            else
            {
                try
                {
                    using var form = new MultipartFormDataContent();
                    form.Add(new StringContent(tgChatId), "chat_id");
                    form.Add(new StringContent(
                        $"📊 [BoxPhone Đối Soát T3] Ngày {dateKey}\n" +
                        $"• Tổng đơn: {total}\n" +
                        $"• Hoàn thành: {completed}\n" +
                        $"• Đang vận chuyển: {transit}\n" +
                        $"• Đã hủy/Lỗi: {cancelled}"), "caption");

                    var fileContent = new ByteArrayContent(xlsxBytes);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue(
                        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
                    form.Add(fileContent, "document", $"BoxPhone_Orders_{dateKey}.xlsx");

                    string tgUrl = $"https://api.telegram.org/bot{tgToken.Trim()}/sendDocument";
                    using var tgResp = await _http.PostAsync(tgUrl, form, ct);
                    telegramSent = tgResp.IsSuccessStatusCode;
                    if (!telegramSent)
                        errors.Add($"Telegram HTTP {(int)tgResp.StatusCode}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "[T3Sync] Telegram sendDocument warning.");
                    errors.Add($"Telegram: {ex.Message}");
                }
            }
        }

        // 2. Partner T3 HMAC-SHA256 Signed JSON Webhook
        if (!string.IsNullOrWhiteSpace(hookUrl))
        {
            if (!hasSafeHookSecret)
            {
                _log.LogError("[T3Sync] Refusing to send T3 webhook without a non-placeholder T3Integration:WebhookSecret.");
                errors.Add("Webhook: Chưa cấu hình T3Integration:WebhookSecret an toàn.");
            }
            else
            {
                var (urlOk, safeHookUri, urlErr) = await SecurityValidation.ValidateOutboundHttpUrlAsync(
                    hookUrl, OutboundUrlPolicy.ExternalWebhook, ct);
                if (!urlOk || safeHookUri is null)
                {
                    _log.LogError("[T3Sync] Rejected unsafe T3 WebhookUrl ({Url}): {Err}",
                        SecurityValidation.RedactUrlSecrets(hookUrl), urlErr);
                    errors.Add($"Webhook: URL không hợp lệ hoặc bị chặn SSRF ({urlErr}).");
                }
                else
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Post, safeHookUri);
                        req.Headers.TryAddWithoutValidation("X-BoxPhone-Signature-256", $"sha256={signatureHex}");
                        req.Headers.TryAddWithoutValidation("X-BoxPhone-Report-Date", dateKey);
                        req.Headers.TryAddWithoutValidation("X-BoxPhone-Delivery-Id", deliveryId);
                        req.Headers.TryAddWithoutValidation("X-BoxPhone-Timestamp", sentAtUtc.ToUnixTimeSeconds().ToString());
                        req.Content = new ByteArrayContent(jsonBytes);
                        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                        using var hookResp = await _http.SendAsync(req, ct);
                        webhookHttpStatus = (int)hookResp.StatusCode;
                        webhookSent = hookResp.IsSuccessStatusCode;
                        if (!webhookSent)
                            errors.Add($"Webhook HTTP {(int)hookResp.StatusCode}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _log.LogWarning(ex, "[T3Sync] Partner webhook warning.");
                        errors.Add($"Webhook: {ex.Message}");
                    }
                }
            }
        }

        bool tgConfigured         = !string.IsNullOrWhiteSpace(tgToken) && !string.IsNullOrWhiteSpace(tgChatId);
        bool hookConfigured       = !string.IsNullOrWhiteSpace(hookUrl);
        bool anyChannelConfigured = tgConfigured || hookConfigured;
        bool deliveredOk = anyChannelConfigured
            && (!tgConfigured || telegramSent)
            && (!hookConfigured || webhookSent)
            && errors.Count == 0;

        string deliveryStatus = !anyChannelConfigured
            ? T3Statuses.NotConfigured
            : (deliveredOk ? T3Statuses.Delivered : T3Statuses.Failed);

        string internalState = T3Statuses.Pending;
        if (orders.Count > 0)
        {
            foreach (var o in orders)
            {
                o.T3DeliveryState  = deliveryStatus;
                o.LastT3DeliveryId = deliveryId;

                if (deliveredOk)
                {
                    o.SyncedToT3         = true;
                    o.LastT3DeliveredUtc = sentAtUtc;
                    if (string.IsNullOrWhiteSpace(o.T3ReconcileStatus)
                        || o.T3ReconcileStatus == T3Statuses.Pending
                        || o.T3ReconcileStatus == T3Statuses.NotConfigured
                        || o.T3ReconcileStatus == T3Statuses.Failed
                        || string.Equals(o.T3ReconcileStatus, "Synced", StringComparison.OrdinalIgnoreCase))
                    {
                        o.T3ReconcileStatus = T3Statuses.Delivered;
                    }
                }
                else
                {
                    o.SyncedToT3 = false;
                    if (o.T3AcknowledgmentState is not (T3Statuses.Approved or T3Statuses.Disputed))
                    {
                        if (string.IsNullOrWhiteSpace(o.T3ReconcileStatus)
                            || o.T3ReconcileStatus == T3Statuses.Pending
                            || o.T3ReconcileStatus == T3Statuses.NotConfigured
                            || o.T3ReconcileStatus == T3Statuses.Failed)
                        {
                            o.T3ReconcileStatus = deliveryStatus;
                        }
                    }
                }
            }
        }

        string msg = !anyChannelConfigured
            ? $"Chưa cấu hình kênh gửi T3 (Telegram/Webhook) cho {total} đơn ngày {dateKey}; dữ liệu nội bộ vẫn ở trạng thái chờ đối soát (NotConfigured)."
            : (deliveredOk
                ? $"Đã gửi đối soát {total} đơn ngày {dateKey} sang T3 thành công (Telegram={telegramSent}, Webhook={webhookSent})."
                : $"Gửi đối soát T3 thất bại cho ngày {dateKey}: {string.Join("; ", errors)}");

        db.T3DeliveryHistories.Add(new T3DeliveryHistoryEntity
        {
            DeliveryId                  = deliveryId,
            OrderDateKey                = dateKey,
            OrderCount                  = total,
            DeliveryStatus              = deliveryStatus,
            InternalReconciliationState = internalState,
            TelegramConfigured          = tgConfigured,
            TelegramSent                = telegramSent,
            WebhookConfigured           = hookConfigured,
            WebhookSent                 = webhookSent,
            WebhookHttpStatus           = webhookHttpStatus,
            SignatureSha256             = signatureHex,
            TriggeredBy                 = string.IsNullOrWhiteSpace(triggeredBy) ? "Admin" : triggeredBy.Trim(),
            SummaryMessage              = msg,
            ErrorsCsv                   = string.Join("; ", errors),
            CreatedUtc                  = sentAtUtc
        });

        await db.SaveChangesAsync(ct);

        return new T3SyncOutcome(
            Success:                     deliveredOk,
            DateKey:                     dateKey,
            OrderCount:                  total,
            TelegramSent:                telegramSent,
            WebhookSent:                 webhookSent,
            SignatureSha256:             signatureHex,
            Message:                     msg,
            DeliveryId:                  deliveryId,
            DeliveryStatus:              deliveryStatus,
            InternalReconciliationState: internalState,
            ExternalChannelConfigured:   anyChannelConfigured);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

public sealed class OrderExportAndT3Service(
    IServiceScopeFactory             scopeFactory,
    ILogger<OrderExportAndT3Service> log,
    IConfiguration?                  config = null,
    HttpClient?                      http   = null)
    : OrderExcelAndT3Service(scopeFactory, log, config, http);
