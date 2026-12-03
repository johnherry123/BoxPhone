// ===========================================================================
// BoxPhone.Server.Api — Shopee Orders & Third-Party (T3) Reconciliation API
//
// Admin Endpoints (/api/orders, RequireAuthorization):
//   GET    /api/orders                        – filter & KPI summary by date/serial/status
//   GET    /api/orders/export-excel           – download 2-sheet .xlsx for date
//   POST   /api/orders/send-t3                – push Excel (Telegram) + HMAC JSON (Webhook)
//   POST   /api/orders/t3-token               – issue Read-Only time-limited T3 partner link
//   GET    /api/orders/t3-tokens              – list active T3 tokens
//   DELETE /api/orders/t3-tokens/{id}         – revoke T3 token immediately
//   GET    /api/orders/accounts               – list ShopeeAccountEntity per device
//   POST   /api/orders/accounts               – bind Shopee username to device serial
//   POST   /api/orders/capture                – manual/scripted clipboard capture
//   PUT    /api/orders/{orderSn}              – update tracking / status / T3 note
//   DELETE /api/orders/{orderSn}              – delete mistaken order
//   POST   /api/orders/refresh-tracking       – trigger immediate CarrierTrackingClient scan
//   POST   /api/orders/check-ui               – trigger immediate DeviceActor UI status scan
//
// Public / Partner T3 Read-Only Portal Endpoints (Allowed on port 5216):
//   GET    /t3/{id}                           – short entry to /reconcile.html
//   GET    /api/t3/reconcile                  – read-only order list & KPIs for T3
//   GET    /api/t3/reconcile/export-excel     – download .xlsx for T3
//   POST   /api/t3/reconcile/{orderSn}        – submit partner T3 reconciliation feedback
// ===========================================================================
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Api;

public static class OrderEndpoints
{
    private const string TokenAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        // =====================================================================
        // 1. ADMIN ORDER & T3 MANAGEMENT ENDPOINTS
        // =====================================================================
        var grp = app.MapGroup("/api/orders").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

        // GET /api/orders?date=YYYY-MM-DD&serial=...&account=...&status=...&search=...&page=1&pageSize=50&sortBy=...&sortDir=desc
        grp.MapGet("/", async (
            HttpContext ctx,
            [FromQuery] string? date,
            [FromQuery] string? serial,
            [FromQuery] string? account,
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] int?    page,
            [FromQuery] int?    pageSize,
            [FromQuery] string? sortBy,
            [FromQuery] string? sortDir,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            string dateKey = NormalizeDateKey(date);

            if (!string.IsNullOrWhiteSpace(serial) && !DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial.Trim()))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            IReadOnlyCollection<string>? allowedSerials = DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User)
                ? null
                : DeviceAccessAuthorizer.GetAllowedSerials(ctx.User);

            ShopeeOrderStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status) &&
                Enum.TryParse<ShopeeOrderStatus>(status.Trim(), ignoreCase: true, out var stVal))
            {
                parsedStatus = stVal;
            }

            bool sortDesc = !string.Equals(sortDir?.Trim(), "asc", StringComparison.OrdinalIgnoreCase);
            var filter = new OrderQueryFilter(
                DateKey:         dateKey,
                DeviceSerial:    serial,
                AccountUsername: account,
                Status:          parsedStatus,
                Search:          search,
                AllowedSerials:  allowedSerials,
                SortBy:          sortBy,
                SortDesc:        sortDesc);

            var kpiQuery = OrderQuerySupport.BuildFilteredQuery(db.ShopeeOrders.AsNoTracking(), filter, includeStatusAndSearch: false);
            var kpiSummary = await OrderQuerySupport.ComputeKpiAsync(kpiQuery, ct);

            var filteredQuery = OrderQuerySupport.BuildFilteredQuery(db.ShopeeOrders.AsNoTracking(), filter, includeStatusAndSearch: true);
            int safePage     = Math.Max(1, page ?? 1);
            int safePageSize = Math.Clamp(pageSize ?? 50, 1, 500);
            int totalCount   = await filteredQuery.CountAsync(ct);
            int totalPages   = Math.Max(1, (int)Math.Ceiling(totalCount / (double)safePageSize));
            if (safePage > totalPages)
                safePage = totalPages;

            var pageEntities = await OrderQuerySupport.ApplySorting(filteredQuery, filter.SortBy, filter.SortDesc)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToListAsync(ct);

            var accounts = DeviceAccessAuthorizer.FilterByScope(
                ctx.User,
                await db.ShopeeAccounts.AsNoTracking().OrderBy(a => a.AssignedDeviceSerial).ToListAsync(ct),
                a => a.AssignedDeviceSerial).ToList();

            var latestDelivery = await db.T3DeliveryHistories.AsNoTracking()
                .Where(d => d.OrderDateKey == dateKey)
                .OrderByDescending(d => d.CreatedUtc)
                .FirstOrDefaultAsync(ct);

            return Results.Ok(new
            {
                date = dateKey,
                kpi  = new
                {
                    total             = kpiSummary.Total,
                    completed         = kpiSummary.Completed,
                    inTransit         = kpiSummary.InTransit,
                    cancelledOrFailed = kpiSummary.CancelledOrFailed,
                    syncedToT3        = kpiSummary.SyncedToT3
                },
                pagination = new
                {
                    page       = safePage,
                    pageSize   = safePageSize,
                    totalCount,
                    totalPages
                },
                filter = new
                {
                    serial  = string.IsNullOrWhiteSpace(serial) ? null : serial.Trim(),
                    account = string.IsNullOrWhiteSpace(account) ? null : account.Trim(),
                    status  = parsedStatus?.ToString(),
                    search  = string.IsNullOrWhiteSpace(search) ? null : search.Trim()
                },
                latestT3Delivery = latestDelivery,
                accounts,
                items = pageEntities.Select(OrderDtoMapper.ToDto).ToList()
            });
        });

        // GET /api/orders/export-excel?date=YYYY-MM-DD&serial=...&account=...&status=...&search=...&scope=filtered|daily
        grp.MapGet("/export-excel", async (
            HttpContext ctx,
            [FromQuery] string? date,
            [FromQuery] string? serial,
            [FromQuery] string? account,
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] string? scope,
            OrderExportAndT3Service exporter,
            CancellationToken ct) =>
        {
            string dateKey = NormalizeDateKey(date);
            bool forceDaily = string.Equals(scope?.Trim(), "daily", StringComparison.OrdinalIgnoreCase);

            if (!forceDaily && !string.IsNullOrWhiteSpace(serial) && !DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial.Trim()))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            IReadOnlyCollection<string>? allowedSerials = DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User)
                ? null
                : DeviceAccessAuthorizer.GetAllowedSerials(ctx.User);

            ShopeeOrderStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status) &&
                Enum.TryParse<ShopeeOrderStatus>(status.Trim(), ignoreCase: true, out var stVal))
            {
                parsedStatus = stVal;
            }

            var filter = forceDaily
                ? new OrderQueryFilter(dateKey, AllowedSerials: allowedSerials)
                : new OrderQueryFilter(dateKey, serial, account, parsedStatus, search, allowedSerials);

            bool isFiltered = !forceDaily && (filter.HasUserSubFilters || string.Equals(scope?.Trim(), "filtered", StringComparison.OrdinalIgnoreCase));
            byte[] xlsx     = await exporter.ExportFilteredExcelFromDbAsync(filter, isFiltered, ct);
            string suffix   = isFiltered ? "_Filtered" : string.Empty;
            return Results.File(
                xlsx,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"BoxPhone_ShopeeOrders_{dateKey}{suffix}.xlsx");
        });

        // POST /api/orders/send-t3
        grp.MapPost("/send-t3", async (
            HttpContext ctx,
            [FromBody] SendT3ReportRequest? req,
            OrderExportAndT3Service exporter,
            CancellationToken ct) =>
        {
            string dateKey = NormalizeDateKey(req?.Date);
            var outcome = await exporter.SendDailyReportToT3Async(
                dateKey,
                req?.WebhookUrl,
                req?.WebhookSecret,
                req?.TelegramBotToken,
                req?.TelegramChatId,
                ct,
                triggeredBy: ctx.User.Identity?.Name ?? "Admin");
            return Results.Ok(outcome);
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // GET /api/orders/t3-deliveries?date=YYYY-MM-DD — Durable T3 delivery audit trail
        grp.MapGet("/t3-deliveries", async (
            [FromQuery] string? date,
            [FromQuery] int? limit,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            int take = Math.Clamp(limit ?? 50, 1, 200);
            var q = db.T3DeliveryHistories.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(date))
            {
                string dk = NormalizeDateKey(date);
                q = q.Where(h => h.OrderDateKey == dk);
            }
            var items = await q.OrderByDescending(h => h.CreatedUtc).Take(take).ToListAsync(ct);
            return Results.Ok(items);
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // GET /api/orders/{orderSn}/t3-history — Durable delivery + partner acknowledgment timeline per order
        grp.MapGet("/{orderSn}/t3-history", async (
            HttpContext ctx,
            string orderSn,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var order = await db.ShopeeOrders.AsNoTracking()
                .FirstOrDefaultAsync(o => o.OrderSn == orderSn.Trim(), ct);
            if (order is null)
                return Results.NotFound(new { error = "Không tìm thấy mã đơn hàng." });
            if (!DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User) &&
                !DeviceAccessAuthorizer.CanAccessDevice(ctx.User, order.DeviceSerial))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var feedbacks = await db.T3ReconcileFeedbacks.AsNoTracking()
                .Where(f => f.OrderSn == order.OrderSn)
                .OrderByDescending(f => f.Id)
                .ToListAsync(ct);
            var deliveries = await db.T3DeliveryHistories.AsNoTracking()
                .Where(d => d.OrderDateKey == order.OrderDateKey)
                .OrderByDescending(d => d.CreatedUtc)
                .Take(25)
                .ToListAsync(ct);

            return Results.Ok(new
            {
                orderSn                 = order.OrderSn,
                orderDateKey            = order.OrderDateKey,
                t3InternalState         = order.T3InternalState,
                t3DeliveryState         = order.T3DeliveryState,
                t3AcknowledgmentState   = order.T3AcknowledgmentState,
                lastT3DeliveryId        = order.LastT3DeliveryId,
                lastT3DeliveredUtc      = order.LastT3DeliveredUtc,
                feedbackHistory         = feedbacks,
                deliveryHistory         = deliveries
            });
        });

        // POST /api/orders/t3-token — Issue time-limited Read-Only Partner T3 reconciliation link
        grp.MapPost("/t3-token", async (
            HttpContext ctx,
            [FromBody] CreateT3TokenRequest req,
            BoxPhoneDbContext db,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            string id      = GenerateRandomId(10);
            string rawSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            string hash    = HashSha256Hex(rawSecret);

            int hours = req.ExpireHours is > 0 ? Math.Min(req.ExpireHours.Value, 24 * 90) : 72;
            string partner = string.IsNullOrWhiteSpace(req.PartnerName)
                ? $"Đối tác T3 #{id[..4].ToUpperInvariant()}"
                : req.PartnerName.Trim();
            string? dateFilter = string.IsNullOrWhiteSpace(req.Date) ? null : NormalizeDateKey(req.Date);

            var entity = new T3ReconcileTokenEntity
            {
                Id          = id,
                PartnerName = partner,
                TokenHash   = hash,
                DateFilter  = dateFilter,
                IsActive    = true,
                ExpiresUtc  = DateTimeOffset.UtcNow.AddHours(hours),
                CreatedUtc  = DateTimeOffset.UtcNow
            };

            db.T3ReconcileTokens.Add(entity);
            await db.SaveChangesAsync(ct);

            string baseUrl = !string.IsNullOrWhiteSpace(tunnel.PublicBaseUrl)
                ? tunnel.PublicBaseUrl.TrimEnd('/')
                : $"{ctx.Request.Scheme}://{ctx.Request.Host}";

            string compositeToken = $"{id}.{rawSecret}";
            string dateQuery = dateFilter is not null ? $"&date={Uri.EscapeDataString(dateFilter)}" : string.Empty;
            string reconcileUrl = $"{baseUrl}/reconcile.html?token={Uri.EscapeDataString(compositeToken)}{dateQuery}";

            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                id           = entity.Id,
                partnerName  = entity.PartnerName,
                token        = compositeToken,
                secret       = rawSecret,
                dateFilter   = entity.DateFilter,
                expiresUtc   = entity.ExpiresUtc,
                reconcileUrl
            });
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        grp.MapGet("/t3-tokens", async (BoxPhoneDbContext db, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var list = (await db.T3ReconcileTokens.AsNoTracking().ToListAsync(ct))
                .OrderByDescending(t => t.CreatedUtc)
                .Select(t => new
                {
                    t.Id,
                    t.PartnerName,
                    t.DateFilter,
                    t.IsActive,
                    isExpired = t.ExpiresUtc <= now,
                    t.ExpiresUtc,
                    t.CreatedUtc
                })
                .ToList();
            return Results.Ok(list);
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        grp.MapDelete("/t3-tokens/{id}", async (HttpContext ctx, string id, BoxPhoneDbContext db, CancellationToken ct) =>
        {
            if (!DestructiveActionGuard.IsConfirmed(ctx))
                return DestructiveActionGuard.ConfirmationRequired($"Thu hồi token đối soát T3 {id}");

            var entity = await db.T3ReconcileTokens.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();
            db.T3ReconcileTokens.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // GET & POST /api/orders/accounts — Assign Shopee Account Username per phone
        grp.MapGet("/accounts", async (HttpContext ctx, BoxPhoneDbContext db, CancellationToken ct) =>
            Results.Ok(DeviceAccessAuthorizer.FilterByScope(
                ctx.User,
                await db.ShopeeAccounts.AsNoTracking().OrderBy(a => a.AssignedDeviceSerial).ToListAsync(ct),
                a => a.AssignedDeviceSerial).ToList()));

        grp.MapPost("/accounts", async (
            HttpContext ctx,
            [FromBody] UpsertShopeeAccountRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.DeviceSerial) || !SecurityValidation.IsValidDeviceSerial(req.DeviceSerial.Trim()))
                return Results.BadRequest(new { error = "Mã thiết bị (DeviceSerial) không hợp lệ." });

            string serial   = req.DeviceSerial.Trim();
            if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            string username     = (req.Username ?? string.Empty).Trim();
            string customerName = (req.CustomerName ?? string.Empty).Trim();
            string actorName    = ctx.User.Identity?.Name ?? "Admin";
            var now             = DateTimeOffset.UtcNow;

            var existing = await db.ShopeeAccounts
                .FirstOrDefaultAsync(a => a.AssignedDeviceSerial == serial, ct);
            var openHistories = await db.ShopeeAccountAssignmentHistory
                .Where(h => h.DeviceSerial == serial && h.UnassignedUtc == null)
                .ToListAsync(ct);

            if (string.IsNullOrWhiteSpace(username))
            {
                if (existing is not null)
                {
                    foreach (var h in openHistories)
                        h.UnassignedUtc = now;

                    db.ShopeeAccountAssignmentHistory.Add(new ShopeeAccountAssignmentHistoryEntity
                    {
                        DeviceSerial  = serial,
                        Username      = existing.Username,
                        CustomerName  = existing.CustomerName,
                        Action        = "Unassigned",
                        ActorName     = actorName,
                        AssignedUtc   = existing.AssignedUtc ?? existing.UpdatedUtc,
                        UnassignedUtc = now
                    });

                    db.ShopeeAccounts.Remove(existing);
                    await db.SaveChangesAsync(ct);
                }
                return Results.Ok(new { serial, username = string.Empty, customerName = string.Empty });
            }

            bool assignmentChanged = existing is null
                || !string.Equals(existing.Username, username, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(customerName) && !string.Equals(existing.CustomerName, customerName, StringComparison.Ordinal));

            if (assignmentChanged)
            {
                foreach (var h in openHistories)
                    h.UnassignedUtc = now;

                db.ShopeeAccountAssignmentHistory.Add(new ShopeeAccountAssignmentHistoryEntity
                {
                    DeviceSerial = serial,
                    Username     = username,
                    CustomerName = customerName,
                    Action       = existing is null ? "Assigned" : "Reassigned",
                    ActorName    = actorName,
                    AssignedUtc  = now
                });
            }

            if (existing is null)
            {
                existing = new ShopeeAccountEntity
                {
                    Id                   = Guid.NewGuid().ToString("N"),
                    AssignedDeviceSerial = serial,
                    Username             = username,
                    CustomerName         = customerName,
                    AssignedUtc          = now,
                    UpdatedUtc           = now
                };
                db.ShopeeAccounts.Add(existing);
            }
            else
            {
                existing.Username = username;
                if (req.CustomerName is not null)
                    existing.CustomerName = customerName;
                if (assignmentChanged)
                    existing.AssignedUtc = now;
                existing.UpdatedUtc = now;
            }

            // Backfill ONLY unassigned today orders (empty AccountUsername) — never overwrite historical attribution!
            string todayKey = VietnamTimeHelper.GetTodayDateKey();
            var todayUnassigned = await db.ShopeeOrders
                .Where(o => o.DeviceSerial == serial && o.OrderDateKey == todayKey && o.AccountUsername == "")
                .ToListAsync(ct);
            foreach (var ord in todayUnassigned)
            {
                ord.AccountUsername = username;
                if (string.IsNullOrWhiteSpace(ord.CustomerName) && !string.IsNullOrWhiteSpace(existing.CustomerName))
                    ord.CustomerName = existing.CustomerName;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(existing);
        });

        // GET /api/orders/accounts/history?serial=...&username=...&limit=100
        grp.MapGet("/accounts/history", async (
            HttpContext ctx,
            [FromQuery] string? serial,
            [FromQuery] string? username,
            [FromQuery] int? limit,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            int take = Math.Clamp(limit ?? 100, 1, 500);
            var q = db.ShopeeAccountAssignmentHistory.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(serial))
            {
                string s = serial.Trim();
                if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, s))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                q = q.Where(h => h.DeviceSerial == s);
            }
            else if (!DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User))
            {
                var allowed = DeviceAccessAuthorizer.GetAllowedSerials(ctx.User).ToList();
                if (allowed.Count == 0)
                    return Results.Ok(Array.Empty<ShopeeAccountAssignmentHistoryEntity>());
                q = q.Where(h => allowed.Contains(h.DeviceSerial));
            }

            if (!string.IsNullOrWhiteSpace(username))
            {
                string uLower = username.Trim().ToLowerInvariant();
                q = q.Where(h => h.Username.ToLower() == uLower);
            }

            var rows = await q.OrderByDescending(h => h.AssignedUtc).ThenByDescending(h => h.Id).Take(take).ToListAsync(ct);
            return Results.Ok(rows);
        });

        // POST /api/orders/capture — Manual / workflow clipboard capture
        grp.MapPost("/capture", async (
            HttpContext ctx,
            [FromBody] ManualOrderCaptureRequest req,
            OrderCaptureCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text))
                return Results.BadRequest(new { error = "Nội dung mã đơn / vận đơn trống." });

            string serial = string.IsNullOrWhiteSpace(req.DeviceSerial) ? "MANUAL" : req.DeviceSerial.Trim();
            if (!string.Equals(serial, "MANUAL", StringComparison.OrdinalIgnoreCase))
            {
                if (!SecurityValidation.IsValidDeviceSerial(serial))
                    return Results.BadRequest(new { error = "Mã thiết bị (DeviceSerial) không hợp lệ." });
                if (!DeviceAccessAuthorizer.CanAccessDevice(ctx.User, serial))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            else if (!DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            var res = await coordinator.ProcessClipboardAsync(serial, req.Text, req.TargetOrderSn, ct);
            return Results.Ok(new
            {
                kind       = res.Kind.ToString(),
                isNewOrder = res.IsNewOrder,
                message    = res.Message,
                order      = res.Order is not null ? OrderDtoMapper.ToDto(res.Order) : null
            });
        });

        // PUT /api/orders/{orderSn} — Update tracking number or status
        grp.MapPut("/{orderSn}", async (
            HttpContext ctx,
            string orderSn,
            [FromBody] UpdateShopeeOrderRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var entity = await db.ShopeeOrders.FindAsync([orderSn.Trim()], ct);
            if (entity is null) return Results.NotFound();
            if (!DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User) &&
                !DeviceAccessAuthorizer.CanAccessDevice(ctx.User, entity.DeviceSerial))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (req.TrackingNumber is not null)
            {
                string tn = req.TrackingNumber.Trim();
                entity.TrackingNumber = string.IsNullOrEmpty(tn) ? null : tn;
                entity.CarrierCode    = string.IsNullOrEmpty(tn)
                    ? string.Empty
                    : (!string.IsNullOrWhiteSpace(req.CarrierCode) ? req.CarrierCode.Trim().ToUpperInvariant() : OrderCaptureCoordinator.DetectCarrierCode(tn));
            }

            if (!string.IsNullOrWhiteSpace(req.Status) &&
                Enum.TryParse<ShopeeOrderStatus>(req.Status.Trim(), ignoreCase: true, out var newSt))
            {
                if (req.ForceUnlockFinalState == true)
                    entity.IsFinalState = false;

                ShopeeStatusMapper.TryApplyStatusUpdate(entity, newSt, req.RawStatusText, DateTimeOffset.UtcNow);
            }
            else if (!string.IsNullOrWhiteSpace(req.RawStatusText) && !entity.IsFinalState)
            {
                var (classified, _) = ShopeeStatusMapper.ClassifyStatus(req.RawStatusText);
                ShopeeStatusMapper.TryApplyStatusUpdate(entity, classified, req.RawStatusText, DateTimeOffset.UtcNow);
            }

            if (req.T3ReconcileStatus is not null)
                entity.T3ReconcileStatus = req.T3ReconcileStatus.Trim();
            if (req.T3ReconcileNote is not null)
                entity.T3ReconcileNote = req.T3ReconcileNote.Trim();

            await db.SaveChangesAsync(ct);
            return Results.Ok(OrderDtoMapper.ToDto(entity));
        });

        grp.MapDelete("/{orderSn}", async (HttpContext ctx, string orderSn, BoxPhoneDbContext db, CancellationToken ct) =>
        {
            if (!DestructiveActionGuard.IsConfirmed(ctx))
                return DestructiveActionGuard.ConfirmationRequired($"Xóa đơn hàng {orderSn}");

            var entity = await db.ShopeeOrders.FindAsync([orderSn.Trim()], ct);
            if (entity is null) return Results.NotFound();
            db.ShopeeOrders.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // POST /api/orders/refresh-tracking — Trigger immediate carrier tracking sweep
        grp.MapPost("/refresh-tracking", async (
            OrderTrackingBackgroundService tracker,
            CancellationToken ct) =>
        {
            var (checkedCnt, updatedCnt) = await tracker.RefreshActiveCarrierTrackingAsync(ct);
            return Results.Ok(new
            {
                checkedCount = checkedCnt,
                updatedCount = updatedCnt,
                message      = $"Đã kiểm tra {checkedCnt} vận đơn đang mở (cập nhật {updatedCnt} đơn)."
            });
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // POST /api/orders/check-ui — Trigger immediate DeviceActor UI inspection for untracked orders
        grp.MapPost("/check-ui", async (
            OrderTrackingBackgroundService tracker,
            CancellationToken ct) =>
        {
            int updated = await tracker.InspectUntrackedOrdersViaDeviceUiAsync(ct);
            return Results.Ok(new
            {
                updatedCount = updated,
                message      = $"Đã rà soát màn hình các máy rảnh (cập nhật {updated} đơn chưa có mã vận đơn)."
            });
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // =====================================================================
        // 2. PARTNER T3 READ-ONLY RECONCILIATION PORTAL ENDPOINTS (Port 5216 OK)
        // =====================================================================

        app.MapGet("/t3/{id}", (string id, [FromQuery] string? t, [FromQuery] string? token, [FromQuery] string? date) =>
        {
            string resolvedToken = !string.IsNullOrWhiteSpace(token)
                ? token.Trim()
                : (!string.IsNullOrWhiteSpace(t) ? $"{id}.{t.Trim()}" : id);
            string qs = $"?token={Uri.EscapeDataString(resolvedToken)}";
            if (!string.IsNullOrWhiteSpace(date))
                qs += $"&date={Uri.EscapeDataString(NormalizeDateKey(date))}";
            return Results.Redirect($"/reconcile.html{qs}");
        });

        app.MapGet("/api/t3/reconcile", async (
            HttpContext ctx,
            [FromQuery] string? token,
            [FromQuery] string? id,
            [FromQuery] string? t,
            [FromQuery] string? date,
            [FromQuery] string? serial,
            [FromQuery] string? account,
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] int?    page,
            [FromQuery] int?    pageSize,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);

            var (resolvedId, resolvedSecret) = ResolveT3Credentials(token, id, t);
            var (ok, err, tokenEntity) = await ValidateT3TokenAsync(db, resolvedId, resolvedSecret, ct);
            if (!ok || tokenEntity is null)
                return Results.Json(new { error = err }, statusCode: 403);
            if (!DeviceAccessAuthorizer.CanT3AccessDate(ctx.User, tokenEntity.DateFilter))
                return Results.StatusCode(403);

            string effectiveDate = !string.IsNullOrWhiteSpace(tokenEntity.DateFilter)
                ? tokenEntity.DateFilter!
                : NormalizeDateKey(date);
            if (!DeviceAccessAuthorizer.CanT3AccessDate(ctx.User, effectiveDate))
                return Results.StatusCode(403);

            ShopeeOrderStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status) &&
                Enum.TryParse<ShopeeOrderStatus>(status.Trim(), ignoreCase: true, out var stVal))
            {
                parsedStatus = stVal;
            }

            var filter = new OrderQueryFilter(effectiveDate, serial, account, parsedStatus, search);
            var kpiQuery = OrderQuerySupport.BuildFilteredQuery(db.ShopeeOrders.AsNoTracking(), filter, includeStatusAndSearch: false);
            var kpiSummary = await OrderQuerySupport.ComputeKpiAsync(kpiQuery, ct);

            var filteredQuery = OrderQuerySupport.BuildFilteredQuery(db.ShopeeOrders.AsNoTracking(), filter, includeStatusAndSearch: true);
            int safePage      = Math.Max(1, page ?? 1);
            int safePageSize  = Math.Clamp(pageSize ?? 200, 1, 500);
            int totalCount    = await filteredQuery.CountAsync(ct);
            int totalPages    = Math.Max(1, (int)Math.Ceiling(totalCount / (double)safePageSize));
            if (safePage > totalPages)
                safePage = totalPages;

            var pageOrders = await OrderQuerySupport.ApplySorting(filteredQuery, "createdUtc", descending: true)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToListAsync(ct);

            var items = pageOrders.Select(o => new
            {
                orderSn               = o.OrderSn,
                trackingNumber        = o.TrackingNumber,
                carrierCode           = o.CarrierCode,
                deviceSerial          = o.DeviceSerial,
                accountUsername       = o.AccountUsername,
                customerName          = o.CustomerName,
                orderDateKey          = o.OrderDateKey,
                status                = o.Status.ToString(),
                statusLabel           = OrderDtoMapper.GetVietnameseStatusLabel(o.Status),
                rawStatusText         = o.RawStatusText,
                isFinalState          = o.IsFinalState,
                t3ReconcileStatus     = o.T3ReconcileStatus,
                t3ReconcileNote       = o.T3ReconcileNote,
                t3InternalState       = o.T3InternalState,
                t3DeliveryState       = o.T3DeliveryState,
                t3AcknowledgmentState = o.T3AcknowledgmentState,
                proofImagePath        = SanitizeProofFileName(o.ProofImagePath) is { } fn ? $"/api/t3/proof/{fn}" : null,
                lastCheckedVn         = VietnamTimeHelper.FormatVietnamDateTime(o.LastCheckedUtc)
            }).ToList();

            return Results.Ok(new
            {
                partnerName = tokenEntity.PartnerName,
                lockedDate  = tokenEntity.DateFilter,
                expiresUtc  = tokenEntity.ExpiresUtc,
                date        = effectiveDate,
                kpi         = new
                {
                    total             = kpiSummary.Total,
                    completed         = kpiSummary.Completed,
                    inTransit         = kpiSummary.InTransit,
                    cancelledOrFailed = kpiSummary.CancelledOrFailed
                },
                pagination = new
                {
                    page       = safePage,
                    pageSize   = safePageSize,
                    totalCount,
                    totalPages
                },
                items
            });
        });

        app.MapGet("/api/t3/reconcile/export-excel", async (
            HttpContext ctx,
            [FromQuery] string? token,
            [FromQuery] string? id,
            [FromQuery] string? t,
            [FromQuery] string? date,
            [FromQuery] string? serial,
            [FromQuery] string? account,
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] string? scope,
            BoxPhoneDbContext db,
            OrderExcelAndT3Service exporter,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);

            var (resolvedId, resolvedSecret) = ResolveT3Credentials(token, id, t);
            var (ok, _, tokenEntity) = await ValidateT3TokenAsync(db, resolvedId, resolvedSecret, ct);
            if (!ok || tokenEntity is null)
                return Results.StatusCode(403);

            string effectiveDate = !string.IsNullOrWhiteSpace(tokenEntity.DateFilter)
                ? tokenEntity.DateFilter!
                : NormalizeDateKey(date);
            if (!DeviceAccessAuthorizer.CanT3AccessDate(ctx.User, effectiveDate))
                return Results.StatusCode(403);

            bool forceDaily = string.Equals(scope?.Trim(), "daily", StringComparison.OrdinalIgnoreCase);
            ShopeeOrderStatus? parsedStatus = null;
            if (!forceDaily && !string.IsNullOrWhiteSpace(status) &&
                Enum.TryParse<ShopeeOrderStatus>(status.Trim(), ignoreCase: true, out var stVal))
            {
                parsedStatus = stVal;
            }

            var filter = forceDaily
                ? new OrderQueryFilter(effectiveDate)
                : new OrderQueryFilter(effectiveDate, serial, account, parsedStatus, search);

            bool isFiltered = !forceDaily && (filter.HasUserSubFilters || string.Equals(scope?.Trim(), "filtered", StringComparison.OrdinalIgnoreCase));
            byte[] xlsx = await exporter.ExportFilteredExcelFromDbAsync(filter, isFiltered, ct);
            string suffix = isFiltered ? "_Filtered" : string.Empty;
            return Results.File(
                xlsx,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"DoiSoat_T3_{effectiveDate}{suffix}.xlsx");
        });

        // Authenticated Admin/Scoped-Operator Order Proof Download
        grp.MapGet("/proof/{fileName}", async (
            HttpContext ctx,
            string fileName,
            BoxPhoneDbContext db,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            string? safeName = SanitizeProofFileName(fileName);
            if (safeName is null)
                return Results.BadRequest(new { error = "Tên tệp ảnh không hợp lệ." });

            if (!DeviceAccessAuthorizer.HasUnrestrictedDeviceScope(ctx.User))
            {
                var allowed = DeviceAccessAuthorizer.GetAllowedSerials(ctx.User).ToList();
                string suffix = $"/{safeName}";
                bool permitted = allowed.Count > 0 && await db.ShopeeOrders.AsNoTracking()
                    .AnyAsync(o => allowed.Contains(o.DeviceSerial)
                                && o.ProofImagePath != null
                                && o.ProofImagePath.EndsWith(suffix), ct);
                if (!permitted)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return ServeProofFile(safeName, env);
        });

        // Authenticated Partner T3 Order Proof Download (Port 5216 OK)
        app.MapGet("/api/t3/proof/{fileName}", async (
            HttpContext ctx,
            string fileName,
            [FromQuery] string? token,
            [FromQuery] string? id,
            [FromQuery] string? t,
            BoxPhoneDbContext db,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);

            var (resolvedId, resolvedSecret) = ResolveT3Credentials(token, id, t);
            var (ok, _, tokenEntity) = await ValidateT3TokenAsync(db, resolvedId, resolvedSecret, ct);
            if (!ok || tokenEntity is null)
                return Results.StatusCode(403);

            string? safeName = SanitizeProofFileName(fileName);
            if (safeName is null)
                return Results.BadRequest(new { error = "Tên tệp ảnh không hợp lệ." });

            if (!string.IsNullOrWhiteSpace(tokenEntity.DateFilter))
            {
                string suffix = $"/{safeName}";
                bool inScopedDate = await db.ShopeeOrders.AsNoTracking()
                    .AnyAsync(o => o.OrderDateKey == tokenEntity.DateFilter
                                && o.ProofImagePath != null
                                && o.ProofImagePath.EndsWith(suffix), ct);
                if (!inScopedDate)
                    return Results.StatusCode(403);
            }

            return ServeProofFile(safeName, env);
        });

        app.MapPost("/api/t3/reconcile/{orderSn}/feedback", async (
            HttpContext ctx,
            string orderSn,
            [FromQuery] string? token,
            [FromQuery] string? id,
            [FromQuery] string? t,
            [FromBody] T3PartnerFeedbackRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);

            var (resolvedId, resolvedSecret) = ResolveT3Credentials(token, id, t);
            var (ok, err, tokenEntity) = await ValidateT3TokenAsync(db, resolvedId, resolvedSecret, ct);
            if (!ok || tokenEntity is null)
                return Results.Json(new { error = err }, statusCode: 403);
            if (!DeviceAccessAuthorizer.CanT3AccessDate(ctx.User, tokenEntity.DateFilter))
                return Results.StatusCode(403);

            string rawDecision = (req.Decision ?? string.Empty).Trim();
            string decision;
            if (string.Equals(rawDecision, "Disputed", StringComparison.OrdinalIgnoreCase))
                decision = "Disputed";
            else if (string.Equals(rawDecision, "Approved", StringComparison.OrdinalIgnoreCase))
                decision = "Approved";
            else
                return Results.BadRequest(new { error = "Decision phải là 'Approved' hoặc 'Disputed'." });

            var order = await db.ShopeeOrders.FindAsync([orderSn.Trim()], ct);
            if (order is null)
                return Results.NotFound(new { error = "Không tìm thấy mã đơn hàng." });

            if (!string.IsNullOrWhiteSpace(tokenEntity.DateFilter) &&
                !string.Equals(order.OrderDateKey, tokenEntity.DateFilter, StringComparison.Ordinal))
            {
                return Results.StatusCode(403);
            }

            string cleanNote = string.IsNullOrWhiteSpace(req.Note) ? string.Empty : req.Note.Trim();
            if (cleanNote.Length > 160) cleanNote = cleanNote[..160];

            string? idemKey = string.IsNullOrWhiteSpace(req.IdempotencyKey)
                ? (ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault())
                : req.IdempotencyKey;
            idemKey = string.IsNullOrWhiteSpace(idemKey) ? null : idemKey.Trim();
            if (idemKey is not null && idemKey.Length > 120) idemKey = idemKey[..120];

            if (idemKey is not null)
            {
                var prior = await db.T3ReconcileFeedbacks.AsNoTracking()
                    .FirstOrDefaultAsync(f => f.OrderSn == order.OrderSn && f.IdempotencyKey == idemKey, ct);
                if (prior is not null)
                {
                    return Results.Ok(new
                    {
                        orderSn               = order.OrderSn,
                        feedbackId            = prior.Id,
                        deduplicated          = true,
                        t3ReconcileStatus     = order.T3ReconcileStatus,
                        t3ReconcileNote       = order.T3ReconcileNote,
                        t3InternalState       = order.T3InternalState,
                        t3DeliveryState       = order.T3DeliveryState,
                        t3AcknowledgmentState = order.T3AcknowledgmentState
                    });
                }
            }

            string suffix = string.IsNullOrEmpty(cleanNote) ? string.Empty : $": {cleanNote}";
            var feedbackEntry = new T3ReconcileFeedbackEntity
            {
                OrderSn        = order.OrderSn,
                OrderDateKey   = order.OrderDateKey,
                PartnerTokenId = tokenEntity.Id,
                PartnerName    = tokenEntity.PartnerName,
                Decision       = decision,
                Note           = cleanNote,
                IdempotencyKey = idemKey,
                CreatedUtc     = DateTimeOffset.UtcNow
            };
            db.T3ReconcileFeedbacks.Add(feedbackEntry);

            order.T3AcknowledgmentState = decision;
            order.T3InternalState       = decision;
            order.T3ReconcileStatus     = decision;
            order.T3ReconcileNote       = $"{decision} ({tokenEntity.PartnerName}){suffix}";
            // Do NOT falsify external delivery flags (SyncedToT3 / T3DeliveryState) on partner feedback!
            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                orderSn               = order.OrderSn,
                feedbackId            = feedbackEntry.Id,
                deduplicated          = false,
                t3ReconcileStatus     = order.T3ReconcileStatus,
                t3ReconcileNote       = order.T3ReconcileNote,
                t3InternalState       = order.T3InternalState,
                t3DeliveryState       = order.T3DeliveryState,
                t3AcknowledgmentState = order.T3AcknowledgmentState
            });
        });

        app.MapGet("/api/t3/reconcile/{orderSn}/history", async (
            HttpContext ctx,
            string orderSn,
            [FromQuery] string? token,
            [FromQuery] string? id,
            [FromQuery] string? t,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);

            var (resolvedId, resolvedSecret) = ResolveT3Credentials(token, id, t);
            var (ok, err, tokenEntity) = await ValidateT3TokenAsync(db, resolvedId, resolvedSecret, ct);
            if (!ok || tokenEntity is null)
                return Results.Json(new { error = err }, statusCode: 403);
            if (!DeviceAccessAuthorizer.CanT3AccessDate(ctx.User, tokenEntity.DateFilter))
                return Results.StatusCode(403);

            var order = await db.ShopeeOrders.AsNoTracking()
                .FirstOrDefaultAsync(o => o.OrderSn == orderSn.Trim(), ct);
            if (order is null)
                return Results.NotFound(new { error = "Không tìm thấy mã đơn hàng." });
            if (!string.IsNullOrWhiteSpace(tokenEntity.DateFilter) &&
                !string.Equals(order.OrderDateKey, tokenEntity.DateFilter, StringComparison.Ordinal))
            {
                return Results.StatusCode(403);
            }

            var history = await db.T3ReconcileFeedbacks.AsNoTracking()
                .Where(f => f.OrderSn == order.OrderSn)
                .OrderByDescending(f => f.Id)
                .Select(f => new
                {
                    f.Id,
                    f.OrderSn,
                    f.PartnerName,
                    f.Decision,
                    f.Note,
                    f.IdempotencyKey,
                    f.CreatedUtc
                })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                orderSn               = order.OrderSn,
                t3DeliveryState       = order.T3DeliveryState,
                t3AcknowledgmentState = order.T3AcknowledgmentState,
                history
            });
        });
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (string? Id, string? Secret) ResolveT3Credentials(string? compositeToken, string? id, string? secret)
    {
        if (!string.IsNullOrWhiteSpace(compositeToken))
        {
            string trimmed = compositeToken.Trim();
            int dot = trimmed.IndexOf('.');
            if (dot > 0 && dot + 1 < trimmed.Length)
                return (trimmed[..dot], trimmed[(dot + 1)..]);
        }
        return (id, secret);
    }

    private static string NormalizeDateKey(string? rawDate)
    {
        if (!string.IsNullOrWhiteSpace(rawDate) &&
            DateOnly.TryParseExact(rawDate.Trim(), "yyyy-MM-dd", out var parsed))
        {
            return parsed.ToString("yyyy-MM-dd");
        }
        return VietnamTimeHelper.GetTodayDateKey();
    }

    private static async Task<(bool Ok, string? Error, T3ReconcileTokenEntity? Token)> ValidateT3TokenAsync(
        BoxPhoneDbContext db, string? id, string? secret, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
            return (false, "Thiếu mã phiên đối soát T3.", null);

        var entity = await db.T3ReconcileTokens.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id.Trim(), ct);
        if (entity is null)
            return (false, "Link đối soát không tồn tại hoặc đã bị thu hồi.", null);

        string candidateHash = HashSha256Hex(secret.Trim());
        bool match = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(entity.TokenHash),
            Encoding.UTF8.GetBytes(candidateHash));
        if (!match)
            return (false, "Mã xác thực đối soát T3 không hợp lệ.", null);

        if (!entity.IsActive)
            return (false, "Link đối soát này đang tạm khóa.", null);

        if (entity.ExpiresUtc <= DateTimeOffset.UtcNow)
            return (false, "Link đối soát này đã hết thời hạn hiệu lực.", null);

        return (true, null, entity);
    }

    private static string GenerateRandomId(int len)
    {
        Span<byte> buf = stackalloc byte[len];
        RandomNumberGenerator.Fill(buf);
        char[] chars = new char[len];
        for (int i = 0; i < len; i++)
            chars[i] = TokenAlphabet[buf[i] % TokenAlphabet.Length];
        return new string(chars);
    }

    private static string HashSha256Hex(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string? SanitizeProofFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string name = Path.GetFileName(raw.Trim());
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..", StringComparison.Ordinal))
            return null;
        if (!name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                return null;
        }
        return name;
    }

    private static IResult ServeProofFile(string fileName, IWebHostEnvironment env)
    {
        string? safeName = SanitizeProofFileName(fileName);
        if (safeName is null)
            return Results.BadRequest(new { error = "Tên tệp ảnh không hợp lệ." });

        string dataRoot = Path.Combine(env.ContentRootPath, "data");
        string proofDir = Path.GetFullPath(OrderCaptureCoordinator.ResolveOrderProofsDirectory(dataRoot));
        string candidate = Path.GetFullPath(Path.Combine(proofDir, safeName));

        if (candidate.StartsWith(proofDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && File.Exists(candidate))
        {
            return Results.File(candidate, "image/jpeg");
        }

        // Fallback read-only lookup for legacy files saved under wwwroot/order-proofs prior to hardening
        string legacyDir = Path.GetFullPath(Path.Combine(env.WebRootPath ?? string.Empty, "order-proofs"));
        if (!string.IsNullOrWhiteSpace(env.WebRootPath))
        {
            string legacyCandidate = Path.GetFullPath(Path.Combine(legacyDir, safeName));
            if (legacyCandidate.StartsWith(legacyDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && File.Exists(legacyCandidate))
            {
                return Results.File(legacyCandidate, "image/jpeg");
            }
        }

        return Results.NotFound();
    }
}
