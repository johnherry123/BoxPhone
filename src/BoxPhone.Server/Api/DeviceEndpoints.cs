// ===========================================================================
// BoxPhone.Server — API Endpoints (Minimal API)
// ===========================================================================
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Android.Commands;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Api;

public static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/devices")
            .RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin)
            .AddEndpointFilter(async (efiContext, next) =>
            {
                if (efiContext.HttpContext.Request.RouteValues.TryGetValue("serial", out var raw))
                {
                    string? serialStr = raw?.ToString();
                    if (!SecurityValidation.IsValidDeviceSerial(serialStr))
                        return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });
                    if (!DeviceAccessAuthorizer.CanAccessDevice(efiContext.HttpContext.User, serialStr))
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                return await next(efiContext);
            });

        // GET /api/devices — Lấy snapshot các thiết bị theo quyền operator/admin
        grp.MapGet("/", (HttpContext ctx, DeviceActorSupervisor supervisor) =>
            Results.Ok(DeviceAccessAuthorizer.FilterByScope(ctx.User, supervisor.GetAllSnapshots(), s => s.Serial).ToList()));

        // GET /api/devices/profiles — Lấy tên gợi nhớ, model & cấu hình mạng lưu trong DB
        grp.MapGet("/profiles", async (
            HttpContext ctx,
            BoxPhone.Infrastructure.Persistence.BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            CancellationToken ct) =>
        {
            var rawList = await db.Devices.AsNoTracking().ToListAsync(ct);
            var list = DeviceAccessAuthorizer.FilterByScope(ctx.User, rawList, d => d.Serial).ToList();
            var accounts = await db.ShopeeAccounts.AsNoTracking().ToListAsync(ct);
            var accMap = accounts
                .Where(a => !string.IsNullOrWhiteSpace(a.AssignedDeviceSerial))
                .GroupBy(a => a.AssignedDeviceSerial!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.UpdatedUtc).First().Username, StringComparer.OrdinalIgnoreCase);

            var enriched = list.Select(d => new
            {
                d.Serial,
                d.Model,
                d.Manufacturer,
                d.ScreenWidth,
                d.ScreenHeight,
                d.DisplayName,
                d.AssignedProxyId,
                d.TargetPackage,
                d.LastKnownIp,
                d.NetworkMode,
                d.LastKnownIsp,
                d.LastKnownTimezone,
                d.ApprovedTemplateId,
                d.AutoResetAfterOrderCaptured,
                d.ProxyProfileId,
                d.Notes,
                d.LastSeenUtc,
                killSwitchLocked = killSwitch.GetState(d.Serial) == KillSwitchState.Active,
                shopeeUsername   = accMap.TryGetValue(d.Serial, out string? u) ? u : string.Empty
            }).ToList();

            return Results.Ok(enriched);
        });

        // GET /api/devices/pending — Danh sách thiết bị mới cắm cáp nhưng đang chờ bấm "Cho phép Gỡ lỗi USB" (unauthorized / offline)
        grp.MapGet("/pending", () => Results.Ok(ScrcpyControlRegistry.GetPendingUsb()))
            .RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // POST /api/devices/scan — Quét ngay lập tức thiết bị mới qua cáp USB (hoặc kết nối thêm ADB IP nếu có)
        grp.MapPost("/scan", async (
            [FromBody] ScanDevicesRequest? req,
            DeviceActorSupervisor supervisor,
            CancellationToken ct) =>
        {
            string? adbExe = RealDeviceTransportFactory.FindAdbExecutable();
            if (!string.IsNullOrWhiteSpace(req?.WirelessAddress) && adbExe is not null)
            {
                string addr = new string(req.WirelessAddress.Trim()
                    .Where(c => char.IsLetterOrDigit(c) || c is '.' or ':' or '-').ToArray());
                try
                {
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = adbExe,
                        Arguments = $"connect {addr}",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    if (p is not null) await p.WaitForExitAsync(ct);
                }
                catch { }
            }

            if (ScrcpyControlRegistry.SharedAdb is { } adb)
            {
                try
                {
                    var all = await adb.GetDeviceListAsync(ct);
                    ScrcpyControlRegistry.UpdatePendingUsb(all);

                    // If any device is stuck "offline", nudge host:reconnect-offline over raw ADB socket
                    if (all.Any(d => string.Equals(d.State, "offline", StringComparison.OrdinalIgnoreCase)))
                    {
                        await adb.ReconnectOfflineAsync(ct);
                    }
                }
                catch { }
            }

            return Results.Ok(new
            {
                connected = supervisor.GetAllSnapshots(),
                pending   = ScrcpyControlRegistry.GetPendingUsb()
            });
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // PUT /api/devices/{serial}/rename — Đổi tên gợi nhớ cho điện thoại (VD: "Shopee_01")
        grp.MapPut("/{serial}/rename", async (
            string serial,
            [FromBody] RenameDeviceRequest req,
            BoxPhone.Infrastructure.Persistence.BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var dev = await db.Devices.FindAsync([serial], ct);
            if (dev is null)
            {
                dev = new BoxPhone.Infrastructure.Persistence.Entities.DeviceEntity
                {
                    Serial      = serial,
                    DisplayName = req.DisplayName?.Trim(),
                    LastSeenUtc = DateTimeOffset.UtcNow
                };
                db.Devices.Add(dev);
            }
            else
            {
                dev.DisplayName = req.DisplayName?.Trim();
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { serial, displayName = dev.DisplayName });
        });

        // GET /api/devices/{serial} — Lấy snapshot 1 thiết bị
        grp.MapGet("/{serial}", (string serial, DeviceActorSupervisor supervisor) =>
        {
            if (!supervisor.TryGet(serial, out var actor) || actor is null)
                return Results.NotFound();
            return Results.Ok(actor.GetSnapshot());
        });

        // GET /api/devices/{serial}/frame.png — Sub-ms in-RAM JPEG from H264FrameDecoder (fallback to screencap only if needed)
        grp.MapGet("/{serial}/frame.png", async (string serial, HttpContext httpCtx, CancellationToken ct) =>
        {
            httpCtx.Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
            httpCtx.Response.Headers.Pragma = "no-cache";
            if (DecoderRegistry.TryGet(serial, out var decoder) && decoder is not null)
            {
                byte[]? ramJpg = decoder.TryEncodeLatestJpeg(quality: 78);
                if (ramJpg is { Length: > 0 })
                    return Results.File(ramJpg, "image/jpeg");
            }

            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.StatusCode(503);
            try
            {
                byte[] png = await adb.ExecBinaryCommandAsync(serial, "screencap -p", ct);
                if (png.Length < 8) return Results.NoContent();
                byte[]? compactJpg = BoxPhone.Vision.H264FrameDecoder.ConvertPngToJpeg(png, quality: 75);
                return compactJpg is { Length: > 0 }
                    ? Results.File(compactJpg, "image/jpeg")
                    : Results.File(png, "image/png");
            }
            catch
            {
                return Results.NoContent();
            }
        });

        // GET /api/devices/{serial}/ip-history — Paginated IP audit log
        grp.MapGet("/{serial}/ip-history", async (
            string serial,
            int page,
            int pageSize,
            Microsoft.EntityFrameworkCore.DbContextOptions<BoxPhone.Infrastructure.Persistence.BoxPhoneDbContext> dbOpts,
            CancellationToken ct) =>
        {
            if (page < 1) page = 1;
            if (pageSize is < 1 or > 200) pageSize = 50;
            await using var db = new BoxPhone.Infrastructure.Persistence.BoxPhoneDbContext(dbOpts);
            var total = await db.IpHistory.CountAsync(h => h.DeviceSerial == serial, ct);
            var rows  = await db.IpHistory.AsNoTracking()
                .Where(h => h.DeviceSerial == serial)
                .OrderByDescending(h => h.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);
            return Results.Ok(new { total, page, pageSize, items = rows });
        });

        // POST /api/devices/{serial}/rotate-ip
        grp.MapPost("/{serial}/rotate-ip", async (
            string serial,
            DeviceActorSupervisor supervisor,
            PcUsbNetworkCoordinator coordinator,
            ShopeeAuthSessionManager authSessions,
            CancellationToken ct) =>
        {
            if (authSessions.IsAuthSessionActive(serial))
                return Results.Conflict(new { error = "Thiết bị đang trong phiên đăng nhập OTP/xác minh — hãy hủy phiên auth trước khi xoay IP." });
            if (!supervisor.TryGet(serial, out _)) return Results.NotFound();
            var rotRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
                serial, requestedMode: "pc-proxy", forceRotate: true, ct);
            return Results.Accepted($"/api/devices/{serial}", rotRes);
        });

        // POST /api/devices/{serial}/reset-circuit-breaker
        grp.MapPost("/{serial}/reset-circuit-breaker", async (string serial, DeviceActorSupervisor supervisor) =>
        {
            bool ok = await supervisor.SendAsync(serial, new ActorMessage.ResetCircuitBreaker());
            return ok ? Results.Ok() : Results.NotFound();
        });

        // POST /api/devices/{serial}/workflow/start
        grp.MapPost("/{serial}/workflow/start",
            async (string serial, [FromBody] StartWorkflowRequest req, DeviceActorSupervisor supervisor, ShopeeAuthSessionManager authSessions, DeviceControlLeaseManager leases, HttpContext httpCtx) =>
            {
                if (authSessions.IsAutomationBlocked(serial))
                    return Results.Conflict(new { error = "Thiết bị đang khóa tự động hóa do phiên OTP hoặc lỗi F00/F01/CAPTCHA cần kiểm tra thủ công." });
                if (!leases.CanControl(serial, ResolveControlOwnerId(httpCtx)))
                    return Results.Json(new { error = "Thiết bị đang được khóa điều khiển bởi phiên khác.", lease = leases.GetSnapshot(serial) }, statusCode: 423);
                bool ok = await supervisor.SendAsync(serial,
                    new ActorMessage.StartWorkflow(req.WorkflowId, req.WorkflowJson));
                return ok ? Results.Accepted() : Results.NotFound();
            });

        // POST /api/devices/{serial}/workflow/stop
        grp.MapPost("/{serial}/workflow/stop", async (string serial, DeviceActorSupervisor supervisor) =>
        {
            bool ok = await supervisor.SendAsync(serial, new ActorMessage.StopWorkflow());
            return ok ? Results.Accepted() : Results.NotFound();
        });

        // GET/POST/DELETE /api/devices/{serial}/control-lock — Per-device exclusive operator/viewer lease
        grp.MapGet("/{serial}/control-lock", (string serial, DeviceControlLeaseManager leases) =>
            Results.Ok(leases.GetSnapshot(serial)));

        grp.MapPost("/{serial}/control-lock", (
            string serial,
            [FromBody] DeviceControlLockRequest? req,
            DeviceControlLeaseManager leases,
            HttpContext httpCtx) =>
        {
            string ownerId = ResolveControlOwnerId(httpCtx, req?.OwnerId);
            string kind    = string.IsNullOrWhiteSpace(req?.HolderKind) ? "Operator" : req!.HolderKind!.Trim();
            TimeSpan? ttl  = req?.TtlSeconds is > 0 ? TimeSpan.FromSeconds(Math.Clamp(req.TtlSeconds.Value, 10, 3600)) : null;
            var res = leases.Acquire(serial, ownerId, kind, ttl, req?.ForceTakeover ?? false);
            return res.Allowed ? Results.Ok(res) : Results.Json(res, statusCode: res.StatusCode);
        });

        grp.MapDelete("/{serial}/control-lock", (
            string serial,
            [FromQuery] string? ownerId,
            [FromQuery] bool? force,
            DeviceControlLeaseManager leases,
            HttpContext httpCtx) =>
        {
            var res = leases.Release(serial, ResolveControlOwnerId(httpCtx, ownerId), force ?? false);
            return res.Allowed ? Results.Ok(res) : Results.Json(res, statusCode: res.StatusCode);
        });

        // POST /api/devices/{serial}/paste — Smart text inject (ASCII direct or UTF-8 Vietnamese paste)
        grp.MapPost("/{serial}/paste", async (
            string serial,
            [FromBody] PasteTextRequest req,
            DeviceControlLeaseManager leases,
            RemoteControlAuditTracker diagnostics,
            ShopeeAuthSessionManager authSessions,
            HttpContext httpCtx,
            CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(req.Text))
                return Results.BadRequest(new { error = "Text is required" });
            if (req.Text.Length > 4096)
                return Results.BadRequest(new { error = "Text vượt quá giới hạn 4096 ký tự." });
            if (req.Text.IndexOf('\0') >= 0)
                return Results.BadRequest(new { error = "Text chứa ký tự null không hợp lệ." });

            string ownerId = ResolveControlOwnerId(httpCtx);
            string? corrId = authSessions.GetSnapshot(serial).CorrelationId;
            if (!leases.CanControl(serial, ownerId))
            {
                diagnostics.RecordLeaseBlocked(serial, $"op:{ownerId}");
                return Results.Json(new { error = "Thiết bị đang được khóa điều khiển bởi phiên khác.", lease = leases.GetSnapshot(serial) }, statusCode: 423);
            }

            if (!ScrcpyControlRegistry.TryGet(serial, out var control) || control is null)
            {
                diagnostics.RecordOperation(serial, $"op:{ownerId}", "paste", false, string.IsNullOrWhiteSpace(corrId) ? null : corrId, connectionErr: "Control channel not active");
                return Results.NotFound(new { error = "Control channel not active for device" });
            }

            await control.SendTextSmartAsync(req.Text, ct);
            diagnostics.RecordOperation(serial, $"op:{ownerId}", $"paste(len={req.Text.Length})", true, string.IsNullOrWhiteSpace(corrId) ? null : corrId);
            return Results.Ok(new { serial, pastedLength = req.Text.Length });
        });

        // POST /api/devices/{serial}/wake — Wake sleeping display & dismiss swipe lockscreen
        grp.MapPost("/{serial}/wake", async (string serial, CancellationToken ct) =>
        {
            if (ScrcpyControlRegistry.TryGet(serial, out var control) && control is not null)
                await control.WakeScreenAsync(ct);

            if (ScrcpyControlRegistry.SharedAdb is { } adb)
            {
                try { await adb.ShellCommandAsync(serial, "input keyevent 224; wm dismiss-keyguard", ct); }
                catch { /* best effort */ }
            }
            return Results.Ok(new { serial, awake = true });
        });

        // POST /api/devices/{serial}/key — Direct sub-ms hardware Android key
        grp.MapPost("/{serial}/key", async (
            string serial,
            [FromBody] KeyPressRequest req,
            DeviceActorSupervisor supervisor,
            DeviceControlLeaseManager leases,
            RemoteControlAuditTracker diagnostics,
            ShopeeAuthSessionManager authSessions,
            HttpContext httpCtx,
            CancellationToken ct) =>
        {
            string ownerId = ResolveControlOwnerId(httpCtx);
            string? corrId = authSessions.GetSnapshot(serial).CorrelationId;
            if (!leases.CanControl(serial, ownerId))
            {
                diagnostics.RecordLeaseBlocked(serial, $"op:{ownerId}");
                return Results.Json(new { error = "Thiết bị đang được khóa điều khiển bởi phiên khác.", lease = leases.GetSnapshot(serial) }, statusCode: 423);
            }
            var code = (AndroidKeyCode)req.KeyCode;
            if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
            {
                await ctrl.InjectKeyAsync(new HardwareKey(code, KeyAction.Down), ct);
                try
                {
                    await Task.Delay(25, ct);
                }
                finally
                {
                    using var upCts = new CancellationTokenSource(1_000);
                    try { await ctrl.InjectKeyAsync(new HardwareKey(code, KeyAction.Up), upCts.Token); } catch { }
                }
                diagnostics.RecordOperation(serial, $"op:{ownerId}", $"key:{req.KeyCode}", true, string.IsNullOrWhiteSpace(corrId) ? null : corrId);
                return Results.Ok(new { serial, keyCode = req.KeyCode });
            }

            bool ok = await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Down)), ct);
            if (!ok)
            {
                diagnostics.RecordOperation(serial, $"op:{ownerId}", $"key:{req.KeyCode}", false, string.IsNullOrWhiteSpace(corrId) ? null : corrId, connectionErr: "Device actor unavailable");
                return Results.NotFound();
            }
            try
            {
                await Task.Delay(30, ct);
            }
            finally
            {
                using var upCts = new CancellationTokenSource(1_000);
                try { await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Up)), upCts.Token); } catch { }
            }
            diagnostics.RecordOperation(serial, $"op:{ownerId}", $"key:{req.KeyCode}", true, string.IsNullOrWhiteSpace(corrId) ? null : corrId);
            return Results.Ok(new { serial, keyCode = req.KeyCode });
        });

        // POST /api/devices/{serial}/unassign-proxy — Detach proxy from device & engage Kill-Switch
        grp.MapPost("/{serial}/unassign-proxy", async (
            string serial,
            BoxPhone.Infrastructure.Persistence.BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            DeviceActorSupervisor supervisor,
            CancellationToken ct) =>
        {
            killSwitch.Engage(serial, KillReason.ManualOverride);
            killSwitch.Engage(serial, KillReason.ManualOverride);
            var dev = await db.Devices.FindAsync([serial], ct);
            if (dev is not null)
            {
                dev.AssignedProxyId   = null;
                dev.ProxyProfileId    = null;
                dev.LastKnownIp       = null;
                dev.LastKnownIsp      = null;
                dev.LastKnownTimezone = null;
                await db.SaveChangesAsync(ct);
            }
            if (supervisor.TryGet(serial, out var actor) && actor is BoxPhone.Runtime.Actors.DeviceActor ca)
                ca.UpdateNetworkTelemetry(string.Empty, 0);

            return Results.Ok(new { serial, unassigned = true });
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // POST /api/devices/{serial}/network-mode — Zero-App, Zero-Leak Proxy Control
        // mode:
        //   "pc-proxy"   — Kiểm tra & kích hoạt lại Proxy Fake IP qua Kernel Redirect/TProxy (WiFi=OFF, 4G=OFF, http_proxy=:0)
        //   "rotate-now" — Tạm dừng Actor -> Khóa KillSwitch -> Force-stop App -> Xoay IP -> Kiểm định ASN/Hosting -> Mở khóa
        grp.MapPost("/{serial}/network-mode", async (
            string serial,
            [FromBody] NetworkModeRequest req,
            PcUsbNetworkCoordinator coordinator,
            ShopeeAuthSessionManager authSessions,
            CancellationToken ct) =>
        {
            string rawMode = (req.Mode ?? "pc-proxy").Trim().ToLowerInvariant();
            if (rawMode == "auto-proxy" || rawMode == "usb-cable" || rawMode == "otg-lan" || rawMode == "lan-bridge")
                rawMode = "pc-proxy";

            if (rawMode == "rotate-now")
            {
                if (authSessions.IsAuthSessionActive(serial))
                    return Results.Conflict(new { error = "Thiết bị đang trong phiên OTP/xác minh — tạm khóa xoay IP để tránh đóng app Shopee giữa chừng." });

                var rotRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
                    serial, requestedMode: "pc-proxy", forceRotate: true, ct);
                return Results.Ok(rotRes);
            }

            if (rawMode == "pc-proxy")
            {
                var applyRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
                    serial, requestedMode: "pc-proxy", forceRotate: false, ct);
                return Results.Ok(applyRes);
            }

            return Results.BadRequest(new { error = "Chế độ mạng không hợp lệ (chỉ hỗ trợ pc-proxy hoặc rotate-now)" });
        });

        // POST /api/devices/{serial}/restore-radios — Give Wi-Fi + mobile data back to the phone
        grp.MapPost("/{serial}/restore-radios", async (
            string serial,
            RadioRestoreService radios,
            CancellationToken ct) =>
        {
            bool ok = await radios.RestoreAsync(serial, ct);
            return ok
                ? Results.Ok(new { serial, restored = true })
                : Results.Problem("Không khôi phục được Wi-Fi/dữ liệu di động (ADB chưa sẵn sàng hoặc máy offline).");
        });

        // POST /api/devices/{serial}/kill-switch — Engage Hard Kill-Switch immediately
        grp.MapPost("/{serial}/kill-switch", (
            string serial,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch) =>
        {
            killSwitch.Engage(serial, KillReason.ManualOverride);
            return Results.Ok(new { serial, state = killSwitch.GetState(serial).ToString() });
        });

        // POST /api/devices/{serial}/open-url — Mở đường dẫn web HTTP/HTTPS an toàn trên điện thoại
        grp.MapPost("/{serial}/open-url", async (
            string serial,
            [FromBody] OpenUrlRequest req,
            DeviceControlLeaseManager leases,
            HttpContext httpCtx,
            CancellationToken ct) =>
        {
            if (!leases.CanControl(serial, ResolveControlOwnerId(httpCtx)))
                return Results.Json(new { error = "Thiết bị đang được khóa điều khiển bởi phiên khác.", lease = leases.GetSnapshot(serial) }, statusCode: 423);
            if (string.IsNullOrWhiteSpace(req.Url))
                return Results.BadRequest(new { error = "URL không hợp lệ" });

            string rawUrl = req.Url.Trim();
            // Reject explicit non-HTTP schemes (javascript:, intent:, file:, content:) before normalizing bare domains
            if (!rawUrl.Contains("://", StringComparison.Ordinal))
            {
                int colonIdx = rawUrl.IndexOf(':');
                int slashIdx = rawUrl.IndexOf('/');
                if (colonIdx > 0 && (slashIdx < 0 || colonIdx < slashIdx))
                {
                    string maybeScheme = rawUrl[..colonIdx];
                    if (maybeScheme.All(char.IsLetterOrDigit))
                        return Results.BadRequest(new { error = "Chỉ hỗ trợ đường dẫn http:// hoặc https://." });
                }
                rawUrl = "https://" + rawUrl;
            }

            if (!SecurityValidation.ValidateOutboundHttpUrl(rawUrl, OutboundUrlPolicy.DeviceBrowserUrl, out var parsedUri, out string? urlErr) ||
                parsedUri is null)
            {
                return Results.BadRequest(new { error = urlErr ?? "URL hoặc scheme không được phép." });
            }

            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.Problem("ADB chưa sẵn sàng");

            string normalizedUrl = parsedUri.AbsoluteUri;
            // Inside sh single quotes, `&` is literal; only `'` must be escaped via '\'' so multi-param query strings work cleanly.
            string shSingleQuoted = "'" + normalizedUrl.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
            await adb.ShellCommandAsync(serial, $"am start -a android.intent.action.VIEW -d {shSingleQuoted}", ct);
            return Results.Ok(new { serial, url = normalizedUrl });
        });

        // POST /api/devices/{serial}/quick-action — Mở nhanh Cài đặt / WiFi / Shopee / TikTok / Dọn ứng dụng
        grp.MapPost("/{serial}/quick-action", async (
            string serial,
            [FromBody] QuickActionRequest req,
            CancellationToken ct) =>
        {
            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.Problem("ADB chưa sẵn sàng");

            string cmd = QuickActionCommands.ForAdmin(req.Action);

            if (string.IsNullOrEmpty(cmd))
                return Results.BadRequest(new { error = "Action không hỗ trợ" });

            string output = await adb.ShellCommandAsync(serial, cmd, ct);
            return Results.Ok(new { serial, action = req.Action, output });
        });

        // POST /api/devices/{serial}/install-apk — Cài file APK trực tiếp từ trình duyệt qua ADB SYNC
        grp.MapPost("/{serial}/install-apk", async (
            string serial,
            HttpRequest httpReq,
            CancellationToken ct) =>
        {
            if (!httpReq.HasFormContentType)
                return Results.BadRequest(new { error = "Cần multipart/form-data chứa file APK" });

            var form = await httpReq.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault();
            if (file is null || file.Length <= 4 || file.Length > SecurityValidation.MaxApkUploadBytes)
                return Results.BadRequest(new { error = $"File APK không hợp lệ hoặc vượt quá giới hạn {SecurityValidation.MaxApkUploadBytes / (1024 * 1024)}MB." });

            byte[] header = new byte[4];
            await using (var peekStream = file.OpenReadStream())
            {
                int read = await peekStream.ReadAsync(header, ct);
                if (!SecurityValidation.IsValidApkUpload(file.FileName, header.AsSpan(0, read), file.Length, out string? apkErr))
                    return Results.BadRequest(new { error = apkErr });
            }

            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.Problem("ADB chưa sẵn sàng");

            using var ms = new MemoryStream((int)file.Length);
            await file.CopyToAsync(ms, ct);
            string remoteApk = $"/data/local/tmp/bp_{Guid.NewGuid():N}.apk";

            await adb.PushFileAsync(serial, ms.GetBuffer().AsMemory(0, (int)ms.Length), remoteApk, 0x1A4, ct);
            string installOut = await adb.ShellCommandAsync(
                serial, $"input keyevent 224; wm dismiss-keyguard; pm install -r -g {remoteApk}; rm -f {remoteApk}", ct);

            bool ok = installOut.Contains("Success", StringComparison.OrdinalIgnoreCase);
            return ok
                ? Results.Ok(new { serial, installed = true, detail = installOut })
                : Results.BadRequest(new { serial, installed = false, error = installOut });
        }).DisableAntiforgery().RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // POST /api/devices/broadcast/rotate-ip — Xoay IP tất cả thiết bị (trừ máy đang OTP)
        grp.MapPost("/broadcast/rotate-ip", (
            DeviceActorSupervisor supervisor,
            PcUsbNetworkCoordinator coordinator,
            ShopeeAuthSessionManager authSessions) =>
        {
            var serials = supervisor.GetAllSnapshots()
                .Select(s => s.Serial)
                .Where(s => !authSessions.IsAuthSessionActive(s))
                .ToArray();
            foreach (string s in serials)
            {
                string copy = s;
                _ = Task.Run(async () =>
                {
                    try { await coordinator.ApplyAndVerifyDeviceNetworkAsync(copy, "pc-proxy", forceRotate: true, CancellationToken.None); }
                    catch { }
                });
            }
            return Results.Accepted();
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        // GET/DELETE /api/devices/{serial}/diagnostics — Structured privacy-safe control & incident diagnostics
        grp.MapGet("/{serial}/diagnostics", (
            string serial,
            RemoteControlAuditTracker diagnostics,
            DeviceActorSupervisor supervisor,
            ShopeeAuthSessionManager authSessions,
            DeviceControlLeaseManager leases,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch) =>
        {
            var snap = diagnostics.GetSnapshot(serial, supervisor, authSessions);
            return Results.Ok(new
            {
                diagnostics = snap,
                controlLease = leases.GetSnapshot(serial),
                killSwitchState = killSwitch.GetState(serial).ToString(),
                authSession = authSessions.GetSnapshot(serial)
            });
        });

        grp.MapDelete("/{serial}/diagnostics", (string serial, RemoteControlAuditTracker diagnostics) =>
        {
            bool cleared = diagnostics.PurgeDeviceDiagnostics(serial);
            return Results.Ok(new { serial, purged = cleared });
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);
    }

    private static string ResolveControlOwnerId(HttpContext ctx, string? explicitOwner = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOwner))
            return explicitOwner.Trim();

        string? header = ctx.Request.Headers["X-Operator-Id"].FirstOrDefault()
                      ?? ctx.Request.Headers["X-BoxPhone-Client"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(header))
            return header.Trim();

        string? identity = ctx.User?.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(identity))
            return identity.Trim();

        return "admin-default";
    }
}

public sealed record DeviceControlLockRequest(
    string? OwnerId       = null,
    string? HolderKind    = null,
    int?    TtlSeconds    = null,
    bool    ForceTakeover = false);
