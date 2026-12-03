// ===========================================================================
// BoxPhone.Server.Api — Customer Isolated Live Gateway & Share Management
//
// Admin Endpoints (RequireAuthorization, ports 5215/5000 ONLY):
//   GET    /api/shares                      – list share links + live public HTTPS tunnel URL
//   POST   /api/shares                      – create customer link
//   PUT    /api/shares/{id}                 – hot-toggle View-Only/Control or Lock/Unlock
//   DELETE /api/shares/{id}                 – revoke & immediately disconnect viewers
//   POST   /api/shares/refresh-tunnel       – rotate/reconnect public HTTPS tunnel
//   POST   /api/shares/viewer-config        – optional custom domain override
//
// Public Customer Gateway Endpoints (Allowed on isolated port 5216):
//   GET    /s/{id}                          – clean customer entry page (?k=secretKey)
//   GET    /api/customer/{id}/manifest      – returns ONLY assigned phones & permission
//   WS     /ws/customer/{id}/{serial}       – 60 FPS H.264 stream + server-enforced View-Only gate
//   GET    /api/customer/{id}/frame/{serial}.png – live PNG fallback for iOS/Zalo WebViews
//   POST   /api/customer/{id}/action/{serial}    – key/wake/paste (ONLY when AllowControl=true)
// ===========================================================================
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Auth;
using BoxPhone.Server.Services;
using BoxPhone.Android.Commands;

namespace BoxPhone.Server.Api;

public static class ShareEndpoints
{
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
    private const int MaxShareExpireHours = 24 * 365;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FrameFallbackGates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerActionGates =
        new(StringComparer.OrdinalIgnoreCase);

    public static void MapShareEndpoints(this IEndpointRouteBuilder app)
    {
        // =====================================================================
        // 1. ADMIN MANAGEMENT ENDPOINTS (Ports 5215 / 5000 ONLY)
        // =====================================================================
        var grp = app.MapGroup("/api/shares").RequireAuthorization(BoxPhonePolicies.AdminOnly);

        grp.MapGet("/", async (
            BoxPhoneDbContext db,
            IWebHostEnvironment env,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            var rows = await db.ShareLinks.AsNoTracking().ToListAsync(ct);
            var now  = DateTimeOffset.UtcNow;

            var items = rows
                .OrderByDescending(r => r.CreatedUtc)
                .Select(r => ToDto(r, now, tunnel))
                .ToList();

            string customDomain  = ReadViewerBaseUrl(env.ContentRootPath);
            string publicBaseUrl = !string.IsNullOrWhiteSpace(customDomain)
                ? customDomain
                : tunnel.PublicBaseUrl;

            return Results.Ok(new
            {
                publicBaseUrl,
                tunnelUrl     = tunnel.PublicBaseUrl,
                tunnelOnline  = tunnel.IsOnline,
                tunnelStatus  = tunnel.StatusMessage,
                viewerBaseUrl = customDomain,
                totalViewers  = tunnel.GetTotalViewerCount(),
                items
            });
        });

        grp.MapPost("/", async (
            HttpContext ctx,
            [FromBody] CreateShareRequest req,
            BoxPhoneDbContext db,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            string[] serials = NormalizeSerials(req.Serials);
            if (serials.Length == 0)
                return Results.BadRequest(new { error = "Vui lòng chọn ít nhất 1 điện thoại cấp cho khách!" });

            string id     = GenerateToken(10);
            string secret = GenerateToken(18);
            string name   = string.IsNullOrWhiteSpace(req.CustomerName)
                ? $"Khách #{id[..4].ToUpperInvariant()}"
                : req.CustomerName.Trim();

            if (req.ExpireHours is < 0)
                return Results.BadRequest(new { error = "Thời hạn chia sẻ không hợp lệ." });

            DateTimeOffset? expiresUtc = (req.ExpireHours is > 0)
                ? DateTimeOffset.UtcNow.AddHours(Math.Min(req.ExpireHours.Value, MaxShareExpireHours))
                : null;

            var entity = new ShareLinkEntity
            {
                Id                = id,
                SecretKey         = ProxySecretProtector.Protect(secret) ?? string.Empty,
                SecretKeyHash     = ProxySecretProtector.ComputeSha256Hex(secret),
                CustomerName      = name,
                AllowedSerialsCsv = string.Join(',', serials),
                AllowControl      = req.AllowControl,
                IsActive          = true,
                ExpiresUtc        = expiresUtc,
                CreatedUtc        = DateTimeOffset.UtcNow
            };

            db.ShareLinks.Add(entity);
            await db.SaveChangesAsync(ct);

            var now = DateTimeOffset.UtcNow;
            tunnel.SyncSharePermission(entity.Id, true, false, entity.AllowControl, entity.ExpiresUtc);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Ok(ToDto(entity, now, tunnel, secret));
        });

        grp.MapGet("/{id}/secret", async (
            HttpContext ctx,
            string id,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var entity = await db.ShareLinks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (entity is null) return Results.NotFound();
            string plaintext = ProxySecretProtector.Unprotect(entity.SecretKey);
            if (string.IsNullOrEmpty(plaintext))
                return Results.Problem("Share secret could not be unprotected.", statusCode: 500);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { id = entity.Id, secretKey = plaintext });
        });

        grp.MapPost("/{id}/rotate-secret", async (
            HttpContext ctx,
            string id,
            BoxPhoneDbContext db,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            var entity = await db.ShareLinks.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();
            string secret = GenerateToken(18);
            entity.SecretKey     = ProxySecretProtector.Protect(secret) ?? string.Empty;
            entity.SecretKeyHash = ProxySecretProtector.ComputeSha256Hex(secret);
            await db.SaveChangesAsync(ct);

            var now = DateTimeOffset.UtcNow;
            bool isExpired = entity.ExpiresUtc.HasValue && entity.ExpiresUtc.Value <= now;
            tunnel.SyncSharePermission(entity.Id, entity.IsActive, isExpired, entity.AllowControl, entity.ExpiresUtc);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Ok(ToDto(entity, now, tunnel, secret));
        });

        grp.MapPut("/{id}", async (
            string id,
            [FromBody] UpdateShareRequest req,
            BoxPhoneDbContext db,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            var entity = await db.ShareLinks.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();

            if (req.ExpireHours is < 0)
                return Results.BadRequest(new { error = "Thời hạn chia sẻ không hợp lệ." });

            if (req.CustomerName is not null && !string.IsNullOrWhiteSpace(req.CustomerName))
                entity.CustomerName = req.CustomerName.Trim();

            if (req.Serials is not null)
            {
                string[] serials = NormalizeSerials(req.Serials);
                if (serials.Length == 0)
                    return Results.BadRequest(new { error = "Phải chọn ít nhất 1 điện thoại!" });
                entity.AllowedSerialsCsv = string.Join(',', serials);
            }

            if (req.AllowControl.HasValue)
                entity.AllowControl = req.AllowControl.Value;

            if (req.IsActive.HasValue)
                entity.IsActive = req.IsActive.Value;

            if (req.ExpireHours.HasValue)
            {
                entity.ExpiresUtc = req.ExpireHours.Value > 0
                    ? DateTimeOffset.UtcNow.AddHours(Math.Min(req.ExpireHours.Value, MaxShareExpireHours))
                    : null;
            }

            await db.SaveChangesAsync(ct);

            var now = DateTimeOffset.UtcNow;
            bool isExpired = entity.ExpiresUtc.HasValue && entity.ExpiresUtc.Value <= now;
            tunnel.SyncSharePermission(entity.Id, entity.IsActive, isExpired, entity.AllowControl, entity.ExpiresUtc);

            return Results.Ok(ToDto(entity, now, tunnel));
        });

        grp.MapDelete("/{id}", async (
            HttpContext ctx,
            string id,
            BoxPhoneDbContext db,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            if (!DestructiveActionGuard.IsConfirmed(ctx))
                return DestructiveActionGuard.ConfirmationRequired($"Thu hồi vĩnh viễn liên kết chia sẻ {id}");

            var entity = await db.ShareLinks.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();
            db.ShareLinks.Remove(entity);
            await db.SaveChangesAsync(ct);
            tunnel.SyncSharePermission(id, false, true, false);
            return Results.NoContent();
        });

        grp.MapPost("/refresh-tunnel", (PublicShareTunnelService tunnel) =>
        {
            tunnel.TriggerReconnect();
            return Results.Ok(new { message = "Đang làm mới kết nối cổng HTTPS từ xa…" });
        });

        grp.MapPost("/viewer-config", async (
            [FromBody] ViewerConfigRequest req,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            string url = (req.ViewerBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(url))
            {
                if (!SecurityValidation.ValidateOutboundHttpUrl(url, OutboundUrlPolicy.DeviceBrowserUrl, out var parsed, out string? urlErr) ||
                    parsed is null)
                {
                    return Results.BadRequest(new { error = urlErr ?? "ViewerBaseUrl phải dùng giao thức http:// hoặc https:// an toàn." });
                }
                url = parsed.AbsoluteUri.TrimEnd('/');
            }
            string cfgPath = Path.Combine(env.ContentRootPath, "viewer-config.json");
            string json = JsonSerializer.Serialize(new { viewerBaseUrl = url });
            await File.WriteAllTextAsync(cfgPath, json, Encoding.UTF8, ct);
            return Results.Ok(new { viewerBaseUrl = url });
        });

        // =====================================================================
        // 2. ISOLATED PUBLIC CUSTOMER GATEWAY ENDPOINTS (Port 5216 + Preview)
        // =====================================================================

        // Clean short customer link: https://xxxx.app.lhr.life/s/{id}?k={secretKey}
        app.MapGet("/s/{id}", async (string id, IWebHostEnvironment env, CancellationToken ct) =>
        {
            string watchPath = Path.Combine(env.WebRootPath, "watch.html");
            if (!File.Exists(watchPath))
                return Results.NotFound("Trang xem chưa sẵn sàng.");

            byte[] bytes = await File.ReadAllBytesAsync(watchPath, ct);
            return Results.File(bytes, "text/html; charset=utf-8");
        });

        // Customer Manifest — returns ONLY assigned devices & permission (0% Proxy/Admin info!)
        app.MapGet("/api/customer/{id}/manifest", async (
            HttpContext ctx,
            string id,
            [FromQuery] string? k,
            BoxPhoneDbContext db,
            DeviceActorSupervisor supervisor,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
            {
                ctx.Response.StatusCode = 429;
                return Results.StatusCode(429);
            }
            if (!DeviceAccessAuthorizer.CanCustomerAccessShare(ctx.User, id))
                return Results.StatusCode(403);

            var (ok, err, share, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || share is null)
                return Results.Json(new { error = err }, statusCode: 403);

            tunnel.SyncSharePermission(share.Id, share.IsActive, false, share.AllowControl, share.ExpiresUtc);

            var profiles = await db.Devices.AsNoTracking()
                .Where(d => serials.Contains(d.Serial))
                .ToDictionaryAsync(d => d.Serial, StringComparer.OrdinalIgnoreCase, ct);

            var onlineSet = supervisor.GetAllSnapshots()
                .Select(s => s.Serial)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var devices = new List<object>(serials.Length);
            for (int i = 0; i < serials.Length; i++)
            {
                string s = serials[i];
                profiles.TryGetValue(s, out var prof);
                var (w, h) = ScrcpyControlRegistry.GetScreenSize(s);
                string friendly = !string.IsNullOrWhiteSpace(prof?.DisplayName)
                    ? prof!.DisplayName!
                    : (!string.IsNullOrWhiteSpace(prof?.Model) ? prof!.Model! : $"Máy #{i + 1:00}");

                devices.Add(new
                {
                    serial = s,
                    index  = i + 1,
                    name   = friendly,
                    width  = w > 0 ? w : 442,
                    height = h > 0 ? h : 960,
                    online = onlineSet.Contains(s)
                });
            }

            return Results.Ok(new
            {
                customerName = share.CustomerName,
                allowControl = share.AllowControl,
                devices
            });
        });

        // Customer 60 FPS H.264 Stream + Server-Enforced View-Only vs Control Gate
        app.Map("/ws/customer/{id}/{serial}", async (
            HttpContext ctx,
            string id,
            string serial,
            [FromQuery] string? k,
            BoxPhoneDbContext db,
            VideoRelayService relay,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
            {
                ctx.Response.StatusCode = 429;
                return;
            }
            if (!SecurityValidation.IsValidDeviceSerial(serial))
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            if (!DeviceAccessAuthorizer.CanCustomerAccessShare(ctx.User, id, serial))
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            var (ok, _, share, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || share is null || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            var kickToken = tunnel.RegisterViewerConnection(share.Id, share.AllowControl, serial);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, kickToken);
            try
            {
                await relay.HandleAsync(
                    ctx,
                    serial,
                    linked.Token,
                    canControl: () => tunnel.IsControlAllowed(share.Id),
                    allowSyncBroadcast: false,
                    controllerId: $"share:{id}");
            }
            finally
            {
                tunnel.UnregisterViewerConnection(share.Id, serial);
            }
        });

        // Customer Live Frame Fallback (<1ms 22KB in-RAM JPEG from H264FrameDecoder, zero USB stall!)
        app.MapGet("/api/customer/{id}/frame/{serial}.png", async (
            HttpContext ctx,
            string id,
            string serial,
            [FromQuery] string? k,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });
            if (!DeviceAccessAuthorizer.CanCustomerAccessShare(ctx.User, id, serial))
                return Results.StatusCode(403);

            var (ok, _, _, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
                return Results.StatusCode(403);

            ctx.Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
            ctx.Response.Headers.Pragma = "no-cache";

            if (DecoderRegistry.TryGet(serial, out var decoder) && decoder is not null)
            {
                byte[]? ramJpg = decoder.TryEncodeLatestJpeg(quality: 78);
                if (ramJpg is { Length: > 0 })
                    return Results.File(ramJpg, "image/jpeg");
            }

            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.StatusCode(503);
            var gate = FrameFallbackGates.GetOrAdd(serial, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(2), ct))
                return Results.StatusCode(429);
            try
            {
                using var capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                capCts.CancelAfter(5_000);
                byte[] png = await adb.ExecBinaryCommandAsync(serial, "screencap -p", capCts.Token);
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
            finally
            {
                gate.Release();
            }
        });

        // Customer Hardware Keys / Wake / Vietnamese Text Input (ONLY when AllowControl == true!)
        app.MapPost("/api/customer/{id}/action/{serial}", async (
            HttpContext ctx,
            string id,
            string serial,
            [FromQuery] string? k,
            [FromBody] CustomerActionRequest req,
            BoxPhoneDbContext db,
            DeviceActorSupervisor supervisor,
            DeviceControlLeaseManager leases,
            PublicShareTunnelService tunnel,
            RemoteControlAuditTracker diagnostics,
            ShopeeAuthSessionManager authSessions,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
            {
                ctx.Response.StatusCode = 429;
                return Results.StatusCode(429);
            }
            if (!DeviceAccessAuthorizer.CanCustomerAccessShare(ctx.User, id))
                return Results.StatusCode(403);
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });
            if (!DeviceAccessAuthorizer.CanCustomerAccessShare(ctx.User, id, serial))
                return Results.StatusCode(403);

            var (ok, err, share, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || share is null || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
                return Results.Json(new { error = err ?? "Không có quyền truy cập thiết bị này." }, statusCode: 403);

            string type = (req.Type ?? string.Empty).Trim().ToLowerInvariant();
            string ctlSession = $"share:{id}";
            string? corrId = authSessions.GetSnapshot(serial).CorrelationId;
            if (string.IsNullOrWhiteSpace(corrId)) corrId = null;

            if (type == "refresh-video")
            {
                // Never inject KEYCODE_WAKEUP (224) on video refresh (prevents synthetic KeyEvent into foreground app).
                diagnostics.RecordOperation(serial, ctlSession, "refresh-video", true, corrId);
                return Results.Ok(new { ok = true });
            }

            if (!share.AllowControl)
                return Results.Json(new { error = "Link này đang ở chế độ Chỉ Xem trực tiếp." }, statusCode: 403);
            if (!leases.CanControl(serial, ctlSession))
            {
                diagnostics.RecordLeaseBlocked(serial, ctlSession);
                return Results.Json(new { error = "Kỹ thuật viên đang khóa thao tác trực tiếp trên thiết bị này." }, statusCode: 423);
            }

            tunnel.MarkDeviceCustomerActivity(share.Id, serial);
            var actionGate = CustomerActionGates.GetOrAdd(serial, _ => new SemaphoreSlim(1, 1));
            await actionGate.WaitAsync(ct);
            try
            {
                if (type == "open-app")
                {
                    string appCmd = QuickActionCommands.ForCustomer(req.Text);
                    if (string.IsNullOrEmpty(appCmd))
                        return Results.BadRequest(new { error = "Ứng dụng không hỗ trợ." });

                    if (ScrcpyControlRegistry.SharedAdb is { } adbApp)
                    {
                        await adbApp.ShellCommandAsync(serial, appCmd, ct);
                        diagnostics.RecordOperation(serial, ctlSession, $"open-app:{req.Text}", true, corrId);
                        return Results.Ok(new { ok = true });
                    }
                    diagnostics.RecordOperation(serial, ctlSession, "open-app", false, corrId, connectionErr: "ADB not ready");
                    return Results.Json(new { error = "Kết nối ADB chưa sẵn sàng." }, statusCode: 503);
                }

                if (type == "wake")
                {
                    if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
                        await ctrl.WakeScreenAsync(ct);
                    if (ScrcpyControlRegistry.SharedAdb is { } adb)
                    {
                        try { await adb.ShellCommandAsync(serial, "input keyevent 224; wm dismiss-keyguard", ct); }
                        catch { }
                    }
                    diagnostics.RecordOperation(serial, ctlSession, "wake", true, corrId);
                    return Results.Ok(new { ok = true });
                }

                if (type == "key" && req.KeyCode is > 0 and <= 350)
                {
                    var code = (AndroidKeyCode)req.KeyCode.Value;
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
                        diagnostics.RecordOperation(serial, ctlSession, $"key:{req.KeyCode.Value}", true, corrId);
                        return Results.Ok(new { ok = true });
                    }

                    bool sent = await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Down)), ct);
                    if (!sent)
                    {
                        diagnostics.RecordOperation(serial, ctlSession, $"key:{req.KeyCode.Value}", false, corrId, connectionErr: "Device actor unavailable");
                        return Results.Json(new { error = "Kênh điều khiển đang kết nối lại, vui lòng thử lại." }, statusCode: 503);
                    }
                    try
                    {
                        await Task.Delay(25, ct);
                    }
                    finally
                    {
                        using var upCts = new CancellationTokenSource(1_000);
                        try { await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Up)), upCts.Token); } catch { }
                    }
                    diagnostics.RecordOperation(serial, ctlSession, $"key:{req.KeyCode.Value}", true, corrId);
                    return Results.Ok(new { ok = true });
                }

                if (type == "paste" && !string.IsNullOrEmpty(req.Text))
                {
                    if (req.Text.IndexOf('\0') >= 0)
                        return Results.BadRequest(new { error = "Nội dung chứa ký tự không hợp lệ." });
                    string safeText = req.Text.Length > 500 ? req.Text[..500] : req.Text;
                    if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
                    {
                        await ctrl.SendTextSmartAsync(safeText, ct);
                        // Privacy invariant: NEVER log req.Text / OTP / sensitive clipboard payload; record length only.
                        diagnostics.RecordOperation(serial, ctlSession, $"text-input(len={safeText.Length})", true, corrId);
                        return Results.Ok(new { ok = true, length = safeText.Length });
                    }
                    diagnostics.RecordOperation(serial, ctlSession, "text-input", false, corrId, connectionErr: "Scrcpy control channel inactive");
                    return Results.Json(new { error = "Kênh điều khiển bàn phím đang khởi động lại, vui lòng thử lại sau giây lát." }, statusCode: 503);
                }

                return Results.BadRequest(new { error = "Thao tác không hợp lệ." });
            }
            finally
            {
                actionGate.Release();
            }
        });

        // Customer Issue Report (allowlisted error codes ONLY: F00, F01, CAPTCHA, OTP_TIMEOUT, etc. — zero free-text/OTP)
        app.MapPost("/api/customer/{id}/report-issue/{serial}", async (
            HttpContext ctx,
            string id,
            string serial,
            [FromQuery] string? k,
            [FromBody] CustomerReportIssueRequest req,
            BoxPhoneDbContext db,
            ShopeeAuthSessionManager authSessions,
            RemoteControlAuditTracker diagnostics,
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
                return Results.StatusCode(429);
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });
            if (!DeviceAccessAuthorizer.CanCustomerAccessShare(ctx.User, id, serial))
                return Results.StatusCode(403);

            var (ok, err, _, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
                return Results.Json(new { error = err ?? "Không có quyền truy cập thiết bị này." }, statusCode: 403);

            if (!RemoteControlAuditTracker.IsAllowedReportedCode(req.Code, out string normalizedCode))
                return Results.BadRequest(new { error = "Mã lỗi báo cáo không nằm trong danh sách cho phép (F00, F01, CAPTCHA, OTP_TIMEOUT, OTP_FAILED, SCREEN_FROZEN, INPUT_ISSUE)." });

            string ctlSession = $"share:{id}";
            if (normalizedCode is "F00" or "F01" or "F02" or "D01" or "M01" or "M02"
                or "CAPTCHA" or "CAPTCHA_REQUIRED" or "OTP_TIMEOUT" or "OTP_FAILED"
                or "OTP_EXPIRED" or "OTP_INVALID" or "ACCOUNT_RESTRICTED" or "HTTP_429")
            {
                await authSessions.RecordProviderOutcomeAsync(
                    serial, normalizedCode, httpStatusCode: null, message: $"Customer reported {normalizedCode} via remote share.", ct: ct);
            }

            string? corrId = authSessions.GetSnapshot(serial).CorrelationId;
            diagnostics.RecordReportedIssue(serial, normalizedCode, "CustomerViewer", ctlSession, string.IsNullOrWhiteSpace(corrId) ? null : corrId);
            return Results.Ok(new { recorded = true, code = normalizedCode });
        });
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task<(bool Ok, string? Error, ShareLinkEntity? Share, string[] Serials)> ValidateCustomerAccessAsync(
        BoxPhoneDbContext db, string id, string? secretKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secretKey))
            return (false, "Thiếu mã truy cập phòng xem.", null, []);

        var share = await db.ShareLinks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        // If SecretKeyHash is populated, validate against hash; otherwise fall back to unprotected comparison
        string providedHash = ProxySecretProtector.ComputeSha256Hex(secretKey.Trim());
        bool keyMatch = share is not null
            && (!string.IsNullOrEmpty(share.SecretKeyHash)
                ? FixedEquals(share.SecretKeyHash, providedHash)
                : FixedEquals(ProxySecretProtector.Unprotect(share.SecretKey) ?? string.Empty, secretKey.Trim()));
        if (share is null || !keyMatch)
            return (false, "Đường dẫn xem không tồn tại hoặc đã bị thu hồi.", null, []);

        if (!share.IsActive)
            return (false, "Chủ hệ thống đang tạm khóa đường dẫn xem này.", null, []);

        if (share.ExpiresUtc.HasValue && share.ExpiresUtc.Value <= DateTimeOffset.UtcNow)
            return (false, "Đường dẫn xem này đã hết thời hạn sử dụng.", null, []);

        string[] serials = share.AllowedSerialsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return (true, null, share, serials);
    }

    private static bool FixedEquals(string a, string b)
    {
        byte[] ha = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        byte[] hb = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(ha, hb);
    }

    private static object ToDto(
        ShareLinkEntity r,
        DateTimeOffset now,
        PublicShareTunnelService tunnel,
        string? plaintextSecret = null)
    {
        string[] serials = r.AllowedSerialsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool isExpired = r.ExpiresUtc.HasValue && r.ExpiresUtc.Value <= now;
        return new
        {
            r.Id,
            SecretKey = plaintextSecret,
            hasSecret = !string.IsNullOrEmpty(r.SecretKey),
            r.CustomerName,
            serials,
            r.AllowControl,
            r.IsActive,
            isExpired,
            liveViewers = tunnel.GetViewerCount(r.Id),
            r.ExpiresUtc,
            r.CreatedUtc
        };
    }

    private static string[] NormalizeSerials(IEnumerable<string>? list)
        => (list ?? [])
            .Where(s => SecurityValidation.IsValidDeviceSerial(s?.Trim()))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string GenerateToken(int length)
    {
        Span<byte> buf = stackalloc byte[length];
        RandomNumberGenerator.Fill(buf);
        char[] chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = Alphabet[buf[i] % Alphabet.Length];
        return new string(chars);
    }

    private static string ReadViewerBaseUrl(string rootPath)
    {
        try
        {
            string cfgPath = Path.Combine(rootPath, "viewer-config.json");
            if (!File.Exists(cfgPath)) return string.Empty;
            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("viewerBaseUrl", out var prop))
                return prop.GetString() ?? string.Empty;
        }
        catch { }
        return string.Empty;
    }
}

public sealed record CustomerReportIssueRequest(string Code);
