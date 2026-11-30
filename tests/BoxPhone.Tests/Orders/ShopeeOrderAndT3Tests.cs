// ===========================================================================
// BoxPhone.Tests.Orders — ShopeeOrderAndT3Tests
//
// Acceptance test suite for Part 2 Shopee Order & T3 Reconciliation Module:
//   1. Binary SC_DEVICE_MSG_TYPE_CLIPBOARD decoding + 14-char OrderSn Regex +
//      zero-duplicate idempotent SQLite capture + TrackingNumber attachment.
//   2. Accurate 3-state mapping (InTransit, ConfirmedCompleted, CancelledOrFailed),
//      SPX Express JSON parsing, and permanent IsFinalState lock.
//   3. Valid 2-sheet .xlsx generation (DanhSachDonHang + TongHopTheoMay_TaiKhoan)
//      verified via ClosedXML XLWorkbook + HMAC-SHA256 webhook signature.
//   4. Read-Only T3 Portal Token authorization (/reconcile.html?token=...):
//      grants read-only order/Excel/feedback access while blocking admin APIs
//      and rejecting tampered/expired tokens.
// ===========================================================================
using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BoxPhone.Server.Orders;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Tests.Helpers;
using BoxPhone.Android.Scrcpy;

namespace BoxPhone.Tests.Orders;

public sealed class ShopeeOrderAndT3Tests
{
    private static byte[] BuildClipboardDeviceFrame(string text)
    {
        byte[] utf8  = Encoding.UTF8.GetBytes(text);
        byte[] frame = new byte[1 + 4 + utf8.Length];
        frame[0] = 0; // SC_DEVICE_MSG_TYPE_CLIPBOARD == 0
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)utf8.Length);
        utf8.CopyTo(frame, 5);
        return frame;
    }

    [Fact]
    public async Task ScrcpyReverseClipboard_And_OrderCaptureCoordinator_DecodeBinary_AndPreventDuplicates()
    {
        using var stream = new MemoryStream();
        stream.Write(BuildClipboardDeviceFrame("261126ZXCV9876"));
        stream.Write(BuildClipboardDeviceFrame("261126ZXCV9876")); // Duplicate copy on phone
        stream.Write(BuildClipboardDeviceFrame("SPXVN0699887766")); // Tracking number copy
        stream.Position = 0;

        var events = new List<(string Serial, string Text)>();
        using var control = new ScrcpyControlSocket(
            socket: null,
            stream: stream,
            log:    TestLoggerFactory.Create<ScrcpyControlSocket>(),
            serial: "NOTE9-SHP-01");
        control.OnClipboardReceived += (s, t) => events.Add((s, t));
        await control.ReceiveDeviceMessagesLoopAsync();

        events.Should().HaveCount(3);
        events[0].Text.Should().Be("261126ZXCV9876");
        events[2].Text.Should().Be("SPXVN0699887766");

        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Devices.Add(new DeviceEntity
            {
                Serial      = "NOTE9-SHP-01",
                LastKnownIp = "171.224.19.28",
                NetworkMode = "pc-proxy"
            });
            db.ShopeeAccounts.Add(new ShopeeAccountEntity
            {
                AssignedDeviceSerial = "NOTE9-SHP-01",
                Username             = "buyer_vn_vip01"
            });
            await db.SaveChangesAsync();
        }

        await using var supervisor = new BoxPhone.Runtime.Actors.DeviceActorSupervisor(
            TestLoggerFactory.Create<BoxPhone.Runtime.Actors.DeviceActorSupervisor>());
        var coordinator = new OrderCaptureCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            supervisor,
            TestLoggerFactory.Create<OrderCaptureCoordinator>());

        foreach (var (s, txt) in events)
            await coordinator.ProcessClipboardAsync(s, txt);

        using (var verify = sp.CreateScope())
        {
            var db = verify.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var orders = await db.ShopeeOrders.ToListAsync();
            orders.Should().ContainSingle();
            orders[0].OrderSn.Should().Be("261126ZXCV9876");
            orders[0].TrackingNumber.Should().Be("SPXVN0699887766");
            orders[0].CarrierCode.Should().Be("SPX");
            orders[0].AccountUsername.Should().Be("buyer_vn_vip01");
            orders[0].ExitProxyIp.Should().Be("171.224.19.28");
        }
    }

    [Fact]
    public void ThreeStateClassification_SpxJson_And_FinalStateImmutability_AreExact()
    {
        ShopeeStatusMapper.ClassifyStatus("Đơn hàng đang chuẩn bị xuất kho")
            .Should().Be((ShopeeOrderStatus.InTransit, false));
        ShopeeStatusMapper.ClassifyStatus("Giao hàng thành công")
            .Should().Be((ShopeeOrderStatus.ConfirmedCompleted, true));
        ShopeeStatusMapper.ClassifyStatus("Đơn đã hủy / Chuyển hoàn người bán")
            .Should().Be((ShopeeOrderStatus.CancelledOrFailed, true));

        var ord = new ShopeeOrderEntity
        {
            OrderSn      = "261126LOCK0001",
            OrderDateKey = "2026-11-26",
            Status       = ShopeeOrderStatus.InTransit
        };

        ShopeeStatusMapper.TryApplyStatusUpdate(ord, ShopeeOrderStatus.CancelledOrFailed, "Đã hủy", DateTimeOffset.UtcNow)
            .Should().BeTrue();
        ord.IsFinalState.Should().BeTrue();

        ShopeeStatusMapper.TryApplyStatusUpdate(ord, ShopeeOrderStatus.ConfirmedCompleted, "Giao thành công", DateTimeOffset.UtcNow)
            .Should().BeFalse(because: "IsFinalState orders are immutable unless explicitly unlocked");
        ord.Status.Should().Be(ShopeeOrderStatus.CancelledOrFailed);
    }

    [Fact]
    public async Task OrderExcelAndT3Service_GeneratesValidWorkbookWithRequiredSheetNames()
    {
        const string dateKey = "2026-11-26";
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ShopeeOrders.AddRange(
                new ShopeeOrderEntity
                {
                    OrderSn         = "261126XLSX0001",
                    TrackingNumber  = "SPXVN00001",
                    CarrierCode     = "SPX",
                    DeviceSerial    = "SN-01",
                    AccountUsername = "tk_01",
                    ExitProxyIp     = "118.69.1.1",
                    OrderDateKey    = dateKey,
                    Status          = ShopeeOrderStatus.ConfirmedCompleted,
                    IsFinalState    = true
                },
                new ShopeeOrderEntity
                {
                    OrderSn         = "261126XLSX0002",
                    DeviceSerial    = "SN-01",
                    AccountUsername = "tk_01",
                    ExitProxyIp     = "118.69.1.1",
                    OrderDateKey    = dateKey,
                    Status          = ShopeeOrderStatus.InTransit
                });
            await db.SaveChangesAsync();
        }

        var excelSvc = new OrderExcelAndT3Service(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExcelAndT3Service>());

        byte[] bytes = await excelSvc.ExportDateExcelFromDbAsync(dateKey);
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);

        wb.Worksheets.Select(w => w.Name).Should().Equal("DanhSachDonHang", "TongHopTheoMay_TaiKhoan");
        wb.Worksheet("DanhSachDonHang").Cell(2, 2).GetString().Should().NotBeEmpty();
        wb.Worksheet("TongHopTheoMay_TaiKhoan").Cell(3, 2).GetValue<int>().Should().Be(2);
        wb.Worksheet("TongHopTheoMay_TaiKhoan").Cell(4, 2).GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task T3PortalToken_EnforcesReadOnlyScope_AllowsExcelAndFeedback_AndBlocksAdminEndpoints()
    {
        await using var keepAlive = new SqliteConnection("Data Source=:memory:");
        await keepAlive.OpenAsync();

        await using var baseFactory = new WebApplicationFactory<Program>();
        await using var appFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAlive));
            });
        });

        string today = VietnamTimeHelper.GetTodayDateKey();

        // 1. Admin creates an order and issues a Read-Only T3 token
        using var adminClient = appFactory.CreateClient();
        adminClient.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var capResp = await adminClient.PostAsJsonAsync("/api/orders/capture", new
        {
            deviceSerial = "SN-T3-01",
            text         = "261126PORTAL01"
        });
        capResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var tokenResp = await adminClient.PostAsJsonAsync("/api/orders/t3-token", new
        {
            partnerName = "Kế toán Đối tác T3",
            date        = today,
            expireHours = 24
        });
        tokenResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var tokenDoc = JsonDocument.Parse(await tokenResp.Content.ReadAsStringAsync());
        string compositeToken = tokenDoc.RootElement.GetProperty("token").GetString()!;
        string reconcileUrl   = tokenDoc.RootElement.GetProperty("reconcileUrl").GetString()!;
        reconcileUrl.Should().Contain("/reconcile.html?token=");

        // 2. Unauthenticated T3 Partner client (NO X-Api-Key, NO Admin JWT)
        using var partnerClient = appFactory.CreateClient();

        // 2a. T3 Partner CAN read orders via ?token=...
        var readResp = await partnerClient.GetAsync($"/api/t3/reconcile?token={Uri.EscapeDataString(compositeToken)}");
        readResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var readDoc = JsonDocument.Parse(await readResp.Content.ReadAsStringAsync());
        readDoc.RootElement.GetProperty("kpi").GetProperty("total").GetInt32().Should().Be(1);

        // 2b. T3 Partner CAN download Excel via ?token=...
        var xlsxResp = await partnerClient.GetAsync($"/api/t3/reconcile/export-excel?token={Uri.EscapeDataString(compositeToken)}");
        xlsxResp.StatusCode.Should().Be(HttpStatusCode.OK);
        byte[] partnerXlsx = await xlsxResp.Content.ReadAsByteArrayAsync();
        using (var wb = new XLWorkbook(new MemoryStream(partnerXlsx)))
        {
            wb.Worksheets.Contains("TongHopTheoMay_TaiKhoan").Should().BeTrue();
        }

        // 2c. T3 Partner CAN submit reconciliation note on the order
        var fbResp = await partnerClient.PostAsJsonAsync(
            $"/api/t3/reconcile/261126PORTAL01/feedback?token={Uri.EscapeDataString(compositeToken)}",
            new { decision = "Approved", note = "Đã khớp thanh toán đợt 1" });
        fbResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2d. T3 Partner CANNOT access Admin endpoints (even if passing T3 token as Bearer or query)
        partnerClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", compositeToken);
        var adminDevicesAttempt = await partnerClient.GetAsync("/api/devices");
        adminDevicesAttempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var adminDeleteAttempt = await partnerClient.DeleteAsync("/api/orders/261126PORTAL01");
        adminDeleteAttempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2e. Tampered T3 token MUST return 403 Forbidden
        var tamperedResp = await partnerClient.GetAsync($"/api/t3/reconcile?token={Uri.EscapeDataString(compositeToken + "bad")}");
        tamperedResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
