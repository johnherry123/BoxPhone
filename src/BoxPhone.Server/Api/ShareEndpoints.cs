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
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Server.Services;
using BoxPhone.Runtime.Actors;

namespace BoxPhone.Server.Api;

public static class ShareEndpoints
{
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    public static void MapShareEndpoints(this IEndpointRouteBuilder app)
    {
        // =====================================================================
        // 1. ADMIN MANAGEMENT ENDPOINTS (Ports 5215 / 5000 ONLY)
        // =====================================================================
        var grp = app.MapGroup("/api/shares").RequireAuthorization();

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

            DateTimeOffset? expiresUtc = (req.ExpireHours is > 0)
                ? DateTimeOffset.UtcNow.AddHours(req.ExpireHours.Value)
                : null;

            var entity = new ShareLinkEntity
            {
                Id                = id,
                SecretKey         = secret,
                SecretKeyHash     = HashToken(secret),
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
            tunnel.SyncSharePermission(entity.Id, true, false, entity.AllowControl);
            return Results.Ok(ToDto(entity, now, tunnel));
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
                    ? DateTimeOffset.UtcNow.AddHours(req.ExpireHours.Value)
                    : null;
            }

            await db.SaveChangesAsync(ct);

            var now = DateTimeOffset.UtcNow;
            bool isExpired = entity.ExpiresUtc.HasValue && entity.ExpiresUtc.Value <= now;
            tunnel.SyncSharePermission(entity.Id, entity.IsActive, isExpired, entity.AllowControl);

            return Results.Ok(ToDto(entity, now, tunnel));
        });

        grp.MapDelete("/{id}", async (
            string id,
            BoxPhoneDbContext db,
            PublicShareTunnelService tunnel,
            CancellationToken ct) =>
        {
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

            var (ok, err, share, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || share is null)
                return Results.Json(new { error = err }, statusCode: 403);

            tunnel.SyncSharePermission(share.Id, share.IsActive, false, share.AllowControl);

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

            var (ok, _, share, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || share is null || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            var kickToken = tunnel.RegisterViewerConnection(share.Id, share.AllowControl);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, kickToken);
            try
            {
                await relay.HandleAsync(
                    ctx,
                    serial,
                    linked.Token,
                    canControl: () => tunnel.IsControlAllowed(share.Id),
                    allowSyncBroadcast: false);
            }
            finally
            {
                tunnel.UnregisterViewerConnection(share.Id);
            }
        });

        // Customer Live Frame Fallback (<1ms 22KB in-RAM JPEG from H264FrameDecoder, zero USB stall!)
        app.MapGet("/api/customer/{id}/frame/{serial}.png", async (
            string id,
            string serial,
            [FromQuery] string? k,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var (ok, _, _, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (!ok || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
                return Results.StatusCode(403);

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
                byte[]? compactJpg = BoxPhone.Runtime.Vision.H264FrameDecoder.ConvertPngToJpeg(png, quality: 75);
                return compactJpg is { Length: > 0 }
                    ? Results.File(compactJpg, "image/jpeg")
                    : Results.File(png, "image/png");
            }
            catch
            {
                return Results.NoContent();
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
            CancellationToken ct) =>
        {
            if (CustomerRateLimiter.IsRateLimited(ctx))
            {
                ctx.Response.StatusCode = 429;
                return Results.StatusCode(429);
            }

            var (ok, err, share, serials) = await ValidateCustomerAccessAsync(db, id, k, ct);
            if (ok && share is not null && string.Equals((req.Type ?? string.Empty).Trim(), "refresh-video", StringComparison.OrdinalIgnoreCase))
            {
                if (ScrcpyControlRegistry.TryGet(serial, out var vCtrl) && vCtrl is not null)
                    await vCtrl.WakeScreenAsync(ct);
                return Results.Ok(new { ok = true });
            }

            if (!ok || share is null || !serials.Contains(serial, StringComparer.OrdinalIgnoreCase))
                return Results.Json(new { error = err ?? "Không có quyền truy cập thiết bị này." }, statusCode: 403);

            if (!share.AllowControl)
                return Results.Json(new { error = "Link này đang ở chế độ Chỉ Xem trực tiếp." }, statusCode: 403);

            string type = (req.Type ?? string.Empty).Trim().ToLowerInvariant();
            if (type == "open-app")
            {
                string appCmd = (req.Text ?? string.Empty).Trim().ToLowerInvariant() switch
                {
                    "shopee"     => "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n com.shopee.vn/com.shopee.app.biz.home.ui.home.HomeActivity 2>/dev/null || am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.shopee.vn",
                    "browser"    => "am start -a android.intent.action.VIEW -d 'https://www.google.com'",
                    "playstore"  => "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n com.android.vending/com.android.vending.AssetBrowserActivity 2>/dev/null || am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.android.vending",
                    "clear-apps" => PcUsbNetworkCoordinator.SafeClearUserAppsCommand,
                    _            => string.Empty
                };
                if (string.IsNullOrEmpty(appCmd))
                    return Results.BadRequest(new { error = "Ứng dụng không hỗ trợ." });

                if (ScrcpyControlRegistry.SharedAdb is { } adbApp)
                    await adbApp.ShellCommandAsync(serial, appCmd, ct);
                return Results.Ok(new { ok = true });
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
                return Results.Ok(new { ok = true });
            }

            if (type == "key" && req.KeyCode is > 0)
            {
                var code = (AndroidKeyCode)req.KeyCode.Value;
                if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
                {
                    await ctrl.InjectKeyAsync(new HardwareKey(code, KeyAction.Down), ct);
                    await Task.Delay(25, ct);
                    await ctrl.InjectKeyAsync(new HardwareKey(code, KeyAction.Up), ct);
                    return Results.Ok(new { ok = true });
                }

                await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Down)), ct);
                await Task.Delay(25, ct);
                await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Up)), ct);
                return Results.Ok(new { ok = true });
            }

            if (type == "paste" && !string.IsNullOrEmpty(req.Text))
            {
                string safeText = req.Text.Length > 500 ? req.Text[..500] : req.Text;
                if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
                {
                    await ctrl.SendTextSmartAsync(safeText, ct);
                    return Results.Ok(new { ok = true });
                }
            }

            return Results.BadRequest(new { error = "Thao tác không hợp lệ." });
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
        // If SecretKeyHash is populated, validate against hash; otherwise fall back to plaintext comparison
        string providedHash = HashToken(secretKey.Trim());
        bool keyMatch = share is not null
            && (!string.IsNullOrEmpty(share.SecretKeyHash)
                ? FixedEquals(share.SecretKeyHash, providedHash)
                : FixedEquals(share.SecretKey, secretKey.Trim()));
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
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static object ToDto(ShareLinkEntity r, DateTimeOffset now, PublicShareTunnelService tunnel)
    {
        string[] serials = r.AllowedSerialsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool isExpired = r.ExpiresUtc.HasValue && r.ExpiresUtc.Value <= now;
        return new
        {
            r.Id,
            r.SecretKey,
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
            .Where(s => !string.IsNullOrWhiteSpace(s))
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

    private static string HashToken(string token)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(hash);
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

public sealed record CreateShareRequest(
    string?   CustomerName,
    string[]? Serials,
    bool      AllowControl,
    int?      ExpireHours);

public sealed record UpdateShareRequest(
    string?   CustomerName,
    string[]? Serials,
    bool?     AllowControl,
    bool?     IsActive,
    int?      ExpireHours);

public sealed record ViewerConfigRequest(string? ViewerBaseUrl);

public sealed record CustomerActionRequest(
    string? Type,
    int?    KeyCode,
    string? Text);

internal static class CustomerRateLimiter
{
    private static readonly ConcurrentDictionary<string, (int Count, DateTime WindowStart)> _counters = new();
    private const int MaxRequestsPerMinute = 240;
    private static long _lastPruneTicks;

    public static bool IsRateLimited(HttpContext ctx)
    {
        string key = ResolveClientIpKey(ctx);
        var now = DateTime.UtcNow;

        if (_counters.Count > 1024 &&
            now.Ticks - Interlocked.Read(ref _lastPruneTicks) > TimeSpan.FromMinutes(2).Ticks)
        {
            Interlocked.Exchange(ref _lastPruneTicks, now.Ticks);
            foreach (var kv in _counters)
            {
                if (now - kv.Value.WindowStart > TimeSpan.FromMinutes(2))
                    _counters.TryRemove(kv.Key, out _);
            }
        }

        var entry = _counters.AddOrUpdate(key,
            _ => (1, now),
            (_, prev) => now - prev.WindowStart > TimeSpan.FromMinutes(1)
                ? (1, now)
                : (prev.Count + 1, prev.WindowStart));
        return entry.Count > MaxRequestsPerMinute;
    }

    private static string ResolveClientIpKey(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is not null && System.Net.IPAddress.IsLoopback(remote))
        {
            string cfIp = ctx.Request.Headers["CF-Connecting-IP"].ToString().Trim();
            if (!string.IsNullOrEmpty(cfIp)) return cfIp;

            string xff = ctx.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrEmpty(xff))
            {
                string first = xff.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(first)) return first;
            }
        }
        return remote?.ToString() ?? "unknown";
    }
}
