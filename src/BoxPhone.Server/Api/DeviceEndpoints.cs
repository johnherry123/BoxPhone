// ===========================================================================
// BoxPhone.Server — API Endpoints (Minimal API)
// ===========================================================================
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Server.Services;

namespace BoxPhone.Server.Api;

public static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/devices").RequireAuthorization();

        // GET /api/devices — Lấy snapshot tất cả thiết bị
        grp.MapGet("/", (DeviceActorSupervisor supervisor) =>
            Results.Ok(supervisor.GetAllSnapshots()));

        // GET /api/devices/profiles — Lấy tên gợi nhớ, model & cấu hình mạng lưu trong DB
        grp.MapGet("/profiles", async (
            BoxPhone.Server.Persistence.BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var list = await db.Devices.AsNoTracking().ToListAsync(ct);
            return Results.Ok(list);
        });

        // GET /api/devices/pending — Danh sách thiết bị mới cắm cáp nhưng đang chờ bấm "Cho phép Gỡ lỗi USB" (unauthorized / offline)
        grp.MapGet("/pending", () => Results.Ok(ScrcpyControlRegistry.GetPendingUsb()));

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

                    // If any device is stuck "offline", nudge adb reconnect offline
                    if (all.Any(d => string.Equals(d.State, "offline", StringComparison.OrdinalIgnoreCase)) && adbExe is not null)
                    {
                        try
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = adbExe,
                                Arguments = "reconnect offline",
                                CreateNoWindow = true,
                                UseShellExecute = false
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return Results.Ok(new
            {
                connected = supervisor.GetAllSnapshots(),
                pending   = ScrcpyControlRegistry.GetPendingUsb()
            });
        });

        // PUT /api/devices/{serial}/rename — Đổi tên gợi nhớ cho điện thoại (VD: "Shopee_01")
        grp.MapPut("/{serial}/rename", async (
            string serial,
            [FromBody] RenameDeviceRequest req,
            BoxPhone.Server.Persistence.BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            var dev = await db.Devices.FindAsync([serial], ct);
            if (dev is null)
            {
                dev = new BoxPhone.Server.Persistence.Entities.DeviceEntity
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

        // GET /api/devices/{serial}/frame.png — Fast in-RAM binary PNG frame fallback (~120ms, zero flash wear)
        grp.MapGet("/{serial}/frame.png", async (string serial, CancellationToken ct) =>
        {
            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.StatusCode(503);
            try
            {
                byte[] png = await adb.ExecBinaryCommandAsync(serial, "screencap -p", ct);
                if (png.Length < 8) return Results.NoContent();
                return Results.File(png, "image/png");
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
            Microsoft.EntityFrameworkCore.DbContextOptions<BoxPhone.Server.Persistence.BoxPhoneDbContext> dbOpts) =>
        {
            if (page < 1) page = 1;
            if (pageSize is < 1 or > 200) pageSize = 50;
            await using var db = new BoxPhone.Server.Persistence.BoxPhoneDbContext(dbOpts);
            var total = await db.IpHistory.CountAsync(h => h.DeviceSerial == serial);
            var rows  = (await db.IpHistory
                .Where(h => h.DeviceSerial == serial)
                .ToListAsync())
                .OrderByDescending(h => h.TimestampUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();
            return Results.Ok(new { total, page, pageSize, items = rows });
        });

        // POST /api/devices/{serial}/rotate-ip
        grp.MapPost("/{serial}/rotate-ip", async (string serial, DeviceActorSupervisor supervisor) =>
        {
            bool ok = await supervisor.SendAsync(serial, new ActorMessage.TriggerIpRotation());
            return ok ? Results.Accepted() : Results.NotFound();
        });

        // POST /api/devices/{serial}/reset-circuit-breaker
        grp.MapPost("/{serial}/reset-circuit-breaker", async (string serial, DeviceActorSupervisor supervisor) =>
        {
            bool ok = await supervisor.SendAsync(serial, new ActorMessage.ResetCircuitBreaker());
            return ok ? Results.Ok() : Results.NotFound();
        });

        // POST /api/devices/{serial}/workflow/start
        grp.MapPost("/{serial}/workflow/start",
            async (string serial, [FromBody] StartWorkflowRequest req, DeviceActorSupervisor supervisor) =>
            {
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

        // POST /api/devices/{serial}/paste — Smart text inject (ASCII direct or UTF-8 Vietnamese paste)
        grp.MapPost("/{serial}/paste", async (
            string serial,
            [FromBody] PasteTextRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(req.Text))
                return Results.BadRequest(new { error = "Text is required" });

            if (!ScrcpyControlRegistry.TryGet(serial, out var control) || control is null)
                return Results.NotFound(new { error = "Control channel not active for device" });

            await control.SendTextSmartAsync(req.Text, ct);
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
            CancellationToken ct) =>
        {
            var code = (AndroidKeyCode)req.KeyCode;
            if (ScrcpyControlRegistry.TryGet(serial, out var ctrl) && ctrl is not null)
            {
                await ctrl.InjectKeyAsync(new HardwareKey(code, KeyAction.Down), ct);
                await Task.Delay(25, ct);
                await ctrl.InjectKeyAsync(new HardwareKey(code, KeyAction.Up), ct);
                return Results.Ok(new { serial, keyCode = req.KeyCode });
            }

            bool ok = await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Down)), ct);
            if (!ok) return Results.NotFound();
            await Task.Delay(30, ct);
            await supervisor.SendAsync(serial, new ActorMessage.InjectManualKey(new HardwareKey(code, KeyAction.Up)), ct);
            return Results.Ok(new { serial, keyCode = req.KeyCode });
        });

        // POST /api/devices/{serial}/unassign-proxy — Detach proxy from device & engage Kill-Switch
        grp.MapPost("/{serial}/unassign-proxy", async (
            string serial,
            BoxPhone.Server.Persistence.BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            DeviceActorSupervisor supervisor,
            CancellationToken ct) =>
        {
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
        });

        // POST /api/devices/{serial}/network-mode — Zero-App, Zero-Leak Proxy Control
        // mode:
        //   "otg-lan"    — Dùng Hub OTG cắm dây LAN (tắt hẳn WiFi & 4G) + Khóa cứng Proxy qua USB
        //   "lan-bridge" — Mượn cầu LAN nội bộ (khi chưa có Hub OTG) + Khóa cứng Proxy qua USB (chặn lộ IP thật 100%)
        //   "pc-proxy"   — Kiểm tra & kích hoạt lại Proxy Fake IP đang gán
        //   "rotate-now" — Gọi Link Reset xoay IP mới ngay lập tức + tự đồng bộ Múi giờ
        grp.MapPost("/{serial}/network-mode", async (
            string serial,
            [FromBody] NetworkModeRequest req,
            PcUsbNetworkCoordinator coordinator,
            CancellationToken ct) =>
        {
            string rawMode = (req.Mode ?? "pc-proxy").Trim().ToLowerInvariant();
            if (rawMode == "auto-proxy") rawMode = "pc-proxy";

            if (rawMode == "rotate-now")
            {
                var rotRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
                    serial, requestedMode: null, forceRotate: true, ct);
                return Results.Ok(rotRes);
            }

            if (rawMode is "otg-lan" or "lan-bridge" or "pc-proxy" or "usb-cable")
            {
                if (rawMode == "usb-cable") rawMode = "pc-proxy";
                var applyRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(
                    serial, requestedMode: rawMode, forceRotate: false, ct);
                return Results.Ok(applyRes);
            }

            return Results.BadRequest(new { error = "Chế độ mạng không hợp lệ (dùng pc-proxy, usb-cable, otg-lan, lan-bridge hoặc rotate-now)" });
        });

        // POST /api/devices/{serial}/kill-switch — Engage Hard Kill-Switch immediately
        grp.MapPost("/{serial}/kill-switch", (
            string serial,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch) =>
        {
            killSwitch.Engage(serial, KillReason.ManualOverride);
            return Results.Ok(new { serial, state = killSwitch.GetState(serial).ToString() });
        });

        // POST /api/devices/{serial}/open-url — Mở đường dẫn web hoặc deep-link trên điện thoại
        grp.MapPost("/{serial}/open-url", async (
            string serial,
            [FromBody] OpenUrlRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Url))
                return Results.BadRequest(new { error = "URL không hợp lệ" });

            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.Problem("ADB chưa sẵn sàng");

            string url = req.Url.Trim();
            if (!url.Contains("://", StringComparison.Ordinal))
                url = "https://" + url;

            string safeUrl = url.Replace("\"", "").Replace("'", "").Replace(";", "").Replace("&", "\\&");
            await adb.ShellCommandAsync(serial, $"am start -a android.intent.action.VIEW -d '{safeUrl}'", ct);
            return Results.Ok(new { serial, url });
        });

        // POST /api/devices/{serial}/quick-action — Mở nhanh Cài đặt / WiFi / Shopee / TikTok / Dọn ứng dụng
        grp.MapPost("/{serial}/quick-action", async (
            string serial,
            [FromBody] QuickActionRequest req,
            CancellationToken ct) =>
        {
            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.Problem("ADB chưa sẵn sàng");

            string cmd = (req.Action ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "settings"      => "am start -a android.settings.SETTINGS",
                "wifi-settings" => "am start -a android.settings.WIFI_SETTINGS",
                "browser"       => "am start -a android.intent.action.VIEW -d 'https://www.google.com'",
                "shopee"        => "monkey -p com.shopee.vn -c android.intent.category.LAUNCHER 1",
                "tiktok"        => "monkey -p com.ss.android.ugc.trill -c android.intent.category.LAUNCHER 1",
                "playstore"     => "monkey -p com.android.vending -c android.intent.category.LAUNCHER 1",
                "clear-apps"    => "input keyevent 3; am kill-all",
                "reboot"        => "svc power reboot",
                _               => string.Empty
            };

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
            var adb = ScrcpyControlRegistry.SharedAdb;
            if (adb is null) return Results.Problem("ADB chưa sẵn sàng");
            if (!httpReq.HasFormContentType)
                return Results.BadRequest(new { error = "Cần multipart/form-data chứa file APK" });

            var form = await httpReq.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "File APK rỗng" });

            using var ms = new MemoryStream((int)file.Length);
            await file.CopyToAsync(ms, ct);
            string remoteApk = $"/data/local/tmp/bp_{Guid.NewGuid():N}.apk";

            await adb.PushFileAsync(serial, ms.GetBuffer().AsMemory(0, (int)ms.Length), remoteApk, 0x1A4, ct);
            string installOut = await adb.ShellCommandAsync(
                serial, $"pm install -r -g {remoteApk}; rm -f {remoteApk}", ct);

            bool ok = installOut.Contains("Success", StringComparison.OrdinalIgnoreCase);
            return ok
                ? Results.Ok(new { serial, installed = true, detail = installOut })
                : Results.BadRequest(new { serial, installed = false, error = installOut });
        }).DisableAntiforgery();

        // POST /api/devices/broadcast/rotate-ip — Xoay IP tất cả thiết bị
        grp.MapPost("/broadcast/rotate-ip", async (DeviceActorSupervisor supervisor) =>
        {
            await supervisor.BroadcastAsync(new ActorMessage.TriggerIpRotation());
            return Results.Accepted();
        });
    }
}

public sealed record StartWorkflowRequest(string WorkflowId, string WorkflowJson);
public sealed record PasteTextRequest(string Text);
public sealed record KeyPressRequest(int KeyCode);
public sealed record NetworkModeRequest(string Mode);
public sealed record RenameDeviceRequest(string? DisplayName);
public sealed record OpenUrlRequest(string Url);
public sealed record QuickActionRequest(string Action);
public sealed record ScanDevicesRequest(string? WirelessAddress = null);

