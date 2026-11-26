// ===========================================================================
// BoxPhone.Tests.Orders — ShopeeOrderModuleTests
//
// End-to-end automated verification for ShopeeOrderModule:
//   1. Reverse SC_DEVICE_MSG_TYPE_CLIPBOARD (msgType=0, 4B BE length + UTF-8)
//      stream decoding + 14-char Shopee Order SN Regex + duplicate OrderSn guard.
//   2. Accurate 3-state mapping (InTransit, ConfirmedCompleted, CancelledOrFailed),
//      SPX Express real JSON parsing, and strict IsFinalState immutability lock.
//   3. ClosedXML 2-sheet .xlsx generation (DanhSachDonHang + TongHopNgay)
//      verified by reading back with XLWorkbook + T3 HMAC-SHA256 webhook sync.
// ===========================================================================
using System.Buffers.Binary;
using System.Net.Http;
using ClosedXML.Excel;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BoxPhone.Server.Orders;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Tests.Helpers;
using BoxPhone.Transport.Scrcpy;

namespace BoxPhone.Tests.Orders;

public sealed class ShopeeOrderModuleTests
{
    // -----------------------------------------------------------------------
    // Helper: Build raw scrcpy reverse device message frames
    // -----------------------------------------------------------------------
    private static byte[] BuildClipboardDeviceFrame(string text)
    {
        byte[] utf8  = Encoding.UTF8.GetBytes(text);
        byte[] frame = new byte[1 + 4 + utf8.Length];
        frame[0] = 0; // SC_DEVICE_MSG_TYPE_CLIPBOARD = 0
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)utf8.Length);
        utf8.CopyTo(frame, 5);
        return frame;
    }

    private static byte[] BuildAckClipboardFrame(ulong sequence = 42)
    {
        byte[] frame = new byte[1 + 8];
        frame[0] = 1; // SC_DEVICE_MSG_TYPE_ACK_CLIPBOARD = 1
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(1, 8), sequence);
        return frame;
    }

    // -----------------------------------------------------------------------
    // Test 1 — Decode SC_DEVICE_MSG_TYPE_CLIPBOARD + 14-char OrderSn Regex +
    //          Duplicate OrderSn Prevention + Auto Tracking Number Attachment
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ClipboardDecoder_And_OrderCaptureCoordinator_Captures14CharOrderSn_WithoutDuplicates()
    {
        // 1a. Regex validation for 14-character Shopee Order SN (^2\d[01]\d[0-3]\d[A-Z0-9]{8}$)
        OrderCaptureCoordinator.IsShopeeOrderSn("261126ABCD1234").Should().BeTrue();
        OrderCaptureCoordinator.IsShopeeOrderSn("250109XY890123").Should().BeTrue();
        OrderCaptureCoordinator.IsShopeeOrderSn("191126ABCD1234").Should().BeFalse(because: "must start with 2\\d");
        OrderCaptureCoordinator.IsShopeeOrderSn("261126SHORT").Should().BeFalse(because: "must be exactly 14 chars");
        OrderCaptureCoordinator.IsShopeeOrderSn("261126abcd1234").Should().BeFalse(because: "suffix must be uppercase A-Z0-9");

        // Tracking Regex validation
        OrderCaptureCoordinator.IsCarrierTrackingNumber("SPXVN0688991122").Should().BeTrue();
        OrderCaptureCoordinator.IsCarrierTrackingNumber("GHN89AB12345").Should().BeTrue();
        OrderCaptureCoordinator.IsCarrierTrackingNumber("841234567890").Should().BeTrue();
        OrderCaptureCoordinator.DetectCarrierCode("SPXVN0688991122").Should().Be("SPX");
        OrderCaptureCoordinator.DetectCarrierCode("GHN89AB12345").Should().Be("GHN");
        OrderCaptureCoordinator.DetectCarrierCode("841234567890").Should().Be("JT");

        // 1b. Binary reverse stream decoding in ScrcpyControlSocket (interleaved ACK + CLIPBOARD packets)
        using var stream = new MemoryStream();
        byte[] ackFrame       = BuildAckClipboardFrame(99);
        byte[] orderFrame1    = BuildClipboardDeviceFrame("261126ABCD1234");
        byte[] dupOrderFrame  = BuildClipboardDeviceFrame("261126ABCD1234");
        byte[] trackingFrame  = BuildClipboardDeviceFrame("SPXVN0688991122");

        stream.Write(ackFrame);
        stream.Write(orderFrame1);
        stream.Write(dupOrderFrame);
        stream.Write(trackingFrame);
        stream.Position = 0;

        var receivedEvents = new List<(string Serial, string Text)>();
        using var controlSocket = new ScrcpyControlSocket(
            socket: null,
            stream: stream,
            log:    TestLoggerFactory.Create<ScrcpyControlSocket>(),
            serial: "R58N900SHP1");

        controlSocket.OnClipboardReceived += (s, txt) => receivedEvents.Add((s, txt));
        await controlSocket.ReceiveDeviceMessagesLoopAsync();

        receivedEvents.Should().HaveCount(3);
        receivedEvents[0].Should().Be(("R58N900SHP1", "261126ABCD1234"));
        receivedEvents[1].Should().Be(("R58N900SHP1", "261126ABCD1234"));
        receivedEvents[2].Should().Be(("R58N900SHP1", "SPXVN0688991122"));

        // 1c. Feed decoded events into OrderCaptureCoordinator backed by SQLite (verify zero duplicate OrderSn!)
        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        using (var seedScope = sp.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Devices.Add(new DeviceEntity
            {
                Serial       = "R58N900SHP1",
                DisplayName  = "Máy Shopee #01",
                LastKnownIp  = "118.69.77.88",
                NetworkMode  = "pc-proxy",
                LastSeenUtc  = DateTimeOffset.UtcNow
            });
            db.ShopeeAccounts.Add(new ShopeeAccountEntity
            {
                AssignedDeviceSerial = "R58N900SHP1",
                Username             = "shopee_buyer_vn01"
            });
            await db.SaveChangesAsync();
        }

        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var coordinator = new OrderCaptureCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            supervisor,
            TestLoggerFactory.Create<OrderCaptureCoordinator>());

        foreach (var (serial, text) in receivedEvents)
        {
            await coordinator.ProcessClipboardAsync(serial, text);
        }

        using (var assertScope = sp.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var allOrders = await db.ShopeeOrders.ToListAsync();

            allOrders.Should().ContainSingle(because: "duplicate clipboard copies of the same OrderSn must upsert, never duplicate");
            var saved = allOrders[0];
            saved.OrderSn.Should().Be("261126ABCD1234");
            saved.TrackingNumber.Should().Be("SPXVN0688991122");
            saved.CarrierCode.Should().Be("SPX");
            saved.AccountUsername.Should().Be("shopee_buyer_vn01");
            saved.ExitProxyIp.Should().Be("118.69.77.88");
            saved.Status.Should().Be(ShopeeOrderStatus.InTransit);
            saved.IsFinalState.Should().BeFalse();
            saved.OrderDateKey.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}$");
        }
    }

    // -----------------------------------------------------------------------
    // Test 2 — 3-State Mapping (InTransit, ConfirmedCompleted, CancelledOrFailed),
    //          SPX JSON Parsing & Permanent IsFinalState Immutability Lock
    // -----------------------------------------------------------------------
    [Fact]
    public async Task StatusMapper_And_TrackingService_AccuratelyMapThreeStates_AndEnforceFinalStateLock()
    {
        // 2a. Direct phrase classification across all 3 canonical states
        ShopeeStatusMapper.ClassifyStatus("Đơn hàng đang được luân chuyển đến kho SOC")
            .Should().Be((ShopeeOrderStatus.InTransit, false));
        ShopeeStatusMapper.ClassifyStatus("Shipper đang giao hàng cho bạn")
            .Should().Be((ShopeeOrderStatus.InTransit, false));

        ShopeeStatusMapper.ClassifyStatus("Giao hàng thành công - Người nhận: Nguyễn Văn A")
            .Should().Be((ShopeeOrderStatus.ConfirmedCompleted, true));
        ShopeeStatusMapper.ClassifyStatus("Delivered: Parcel has been delivered")
            .Should().Be((ShopeeOrderStatus.ConfirmedCompleted, true));

        ShopeeStatusMapper.ClassifyStatus("Giao không thành công - Đang chuyển hoàn về người bán")
            .Should().Be((ShopeeOrderStatus.CancelledOrFailed, true));
        ShopeeStatusMapper.ClassifyStatus("Đơn hàng đã hủy bởi người mua")
            .Should().Be((ShopeeOrderStatus.CancelledOrFailed, true));
        ShopeeStatusMapper.ClassifyStatus("Returned to sender (Cancelled)")
            .Should().Be((ShopeeOrderStatus.CancelledOrFailed, true));

        // 2b. Real SPX Express API JSON payload parsing
        const string spxDeliveredJson = """
        {
          "retcode": 0,
          "data": {
            "sls_tracking_info": {
              "sls_tn": "SPXVN0688991122",
              "records": [
                {
                  "tracking_code": "F800",
                  "tracking_name": "Delivered",
                  "milestone_name": "Đã giao",
                  "buyer_description": "Giao hàng thành công"
                }
              ]
            }
          }
        }
        """;

        var spxParsed = SpxExpressTrackingAdapter.ParseSpxTrackingJson(spxDeliveredJson);
        spxParsed.Should().NotBeNull();
        spxParsed!.Status.Should().Be(ShopeeOrderStatus.ConfirmedCompleted);
        spxParsed.IsFinalState.Should().BeTrue();
        spxParsed.CarrierCode.Should().Be("SPX");

        // 2c. Verify IsFinalState lock in both ShopeeStatusMapper and OrderTrackingBackgroundService
        var order = new ShopeeOrderEntity
        {
            OrderSn        = "261126FINAL001",
            TrackingNumber = "SPXVN0688991122",
            CarrierCode    = "SPX",
            OrderDateKey   = "2026-11-26",
            Status         = ShopeeOrderStatus.InTransit,
            IsFinalState   = false
        };

        // Transition InTransit -> ConfirmedCompleted locks IsFinalState = true
        bool appliedFirst = ShopeeStatusMapper.TryApplyStatusUpdate(
            order, ShopeeOrderStatus.ConfirmedCompleted, "Giao hàng thành công", DateTimeOffset.UtcNow);
        appliedFirst.Should().BeTrue();
        order.Status.Should().Be(ShopeeOrderStatus.ConfirmedCompleted);
        order.IsFinalState.Should().BeTrue();

        // Attempting to overwrite a finalized order MUST be rejected 100%
        bool appliedAfterFinal = ShopeeStatusMapper.TryApplyStatusUpdate(
            order, ShopeeOrderStatus.InTransit, "Đang giao", DateTimeOffset.UtcNow);
        appliedAfterFinal.Should().BeFalse(because: "IsFinalState=true orders must never be mutated again");
        order.Status.Should().Be(ShopeeOrderStatus.ConfirmedCompleted);

        // Verify OrderTrackingBackgroundService skips IsFinalState == true orders without calling carrier API
        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ShopeeOrders.Add(order);
            db.ShopeeOrders.Add(new ShopeeOrderEntity
            {
                OrderSn        = "261126OPEN0002",
                TrackingNumber = "SPXVN0600000002",
                CarrierCode    = "SPX",
                OrderDateKey   = "2026-11-26",
                Status         = ShopeeOrderStatus.InTransit,
                IsFinalState   = false
            });
            await db.SaveChangesAsync();
        }

        int adapterCalls = 0;
        var fakeAdapter = Substitute.For<ICarrierTrackingAdapter>();
        fakeAdapter.CarrierCode.Returns("SPX");
        fakeAdapter.CanHandle(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        fakeAdapter.QueryAsync(Arg.Any<string>(), Arg.Any<HttpClient>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                Interlocked.Increment(ref adapterCalls);
                string tn = ci.ArgAt<string>(0);
                tn.Should().Be("SPXVN0600000002", because: "finalized order 261126FINAL001 must be skipped");
                return Task.FromResult<CarrierTrackingLookupResult?>(new CarrierTrackingLookupResult(
                    true, ShopeeOrderStatus.CancelledOrFailed, true, "Đã hủy / Chuyển hoàn", "SPX"));
            });

        var trackingClient = new CarrierTrackingClient(
            TestLoggerFactory.Create<CarrierTrackingClient>(),
            adapters: [fakeAdapter]);
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var bgService = new OrderTrackingBackgroundService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            trackingClient,
            supervisor,
            TestLoggerFactory.Create<OrderTrackingBackgroundService>());

        var (checkedCnt, updatedCnt) = await bgService.RefreshActiveCarrierTrackingAsync();
        checkedCnt.Should().Be(1);
        updatedCnt.Should().Be(1);
        adapterCalls.Should().Be(1);

        // Second sweep: BOTH orders now have IsFinalState == true -> 0 checks!
        var (checkedSecond, _) = await bgService.RefreshActiveCarrierTrackingAsync();
        checkedSecond.Should().Be(0, because: "all finalized orders must be skipped on subsequent tracking sweeps");
    }

    // -----------------------------------------------------------------------
    // Test 3 — Valid 2-Sheet .xlsx Export Readable by XLWorkbook +
    //          HMAC-SHA256 Signed T3 Webhook Sync
    // -----------------------------------------------------------------------
    [Fact]
    public async Task OrderExportAndT3Service_ExportsValidTwoSheetXlsx_AndSendsSignedT3Webhook()
    {
        const string dateKey = "2026-11-26";

        await using var keepAliveConn = new SqliteConnection("Data Source=:memory:");
        await keepAliveConn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(keepAliveConn));
        await using var sp = services.BuildServiceProvider();

        var sampleOrders = new List<ShopeeOrderEntity>
        {
            new()
            {
                OrderSn         = "261126COMP0001",
                TrackingNumber  = "SPXVN00112233",
                CarrierCode     = "SPX",
                DeviceSerial    = "SN-PHONE-01",
                AccountUsername = "acc_shopee_01",
                ExitProxyIp     = "118.69.11.22",
                OrderDateKey    = dateKey,
                Status          = ShopeeOrderStatus.ConfirmedCompleted,
                RawStatusText   = "Giao hàng thành công",
                IsFinalState    = true
            },
            new()
            {
                OrderSn         = "261126TRAN0002",
                TrackingNumber  = "GHN99887766",
                CarrierCode     = "GHN",
                DeviceSerial    = "SN-PHONE-01",
                AccountUsername = "acc_shopee_01",
                ExitProxyIp     = "118.69.11.22",
                OrderDateKey    = dateKey,
                Status          = ShopeeOrderStatus.InTransit,
                RawStatusText   = "Đang luân chuyển",
                IsFinalState    = false
            },
            new()
            {
                OrderSn         = "261126CANC0003",
                TrackingNumber  = "849988776655",
                CarrierCode     = "JT",
                DeviceSerial    = "SN-PHONE-02",
                AccountUsername = "acc_shopee_02",
                ExitProxyIp     = "171.224.33.44",
                OrderDateKey    = dateKey,
                Status          = ShopeeOrderStatus.CancelledOrFailed,
                RawStatusText   = "Đã hủy đơn",
                IsFinalState    = true
            }
        };

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Devices.Add(new DeviceEntity { Serial = "SN-PHONE-01", DisplayName = "Máy 01" });
            db.Devices.Add(new DeviceEntity { Serial = "SN-PHONE-02", DisplayName = "Máy 02" });
            db.ShopeeOrders.AddRange(sampleOrders);
            await db.SaveChangesAsync();
        }

        string? capturedSigHeader = null;
        byte[]? capturedWebhookBody = null;
        var mockHttp = new HttpClient(new DelegateHttpHandler(async req =>
        {
            if (req.Headers.TryGetValues("X-BoxPhone-Signature-256", out var vals))
                capturedSigHeader = vals.FirstOrDefault();
            capturedWebhookBody = req.Content is not null ? await req.Content.ReadAsByteArrayAsync() : [];
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var exporter = new OrderExportAndT3Service(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            config: null,
            http:   mockHttp);

        // 3a. Export .xlsx and read back using ClosedXML XLWorkbook
        byte[] xlsxBytes = await exporter.ExportDateExcelFromDbAsync(dateKey);
        xlsxBytes.Should().NotBeNullOrEmpty();

        using var ms = new MemoryStream(xlsxBytes);
        using var wb = new XLWorkbook(ms);

        wb.Worksheets.Count.Should().Be(2);
        var wsList    = wb.Worksheet("DanhSachDonHang");
        var wsSummary = wb.Worksheet("TongHopTheoMay_TaiKhoan");

        wsList.Should().NotBeNull();
        wsSummary.Should().NotBeNull();

        // Verify Sheet 1 rows & Vietnamese 3-group status labels
        var exportedOrderSns = new[]
        {
            wsList.Cell(2, 2).GetString(),
            wsList.Cell(3, 2).GetString(),
            wsList.Cell(4, 2).GetString()
        };
        exportedOrderSns.Should().BeEquivalentTo(["261126COMP0001", "261126TRAN0002", "261126CANC0003"]);

        var exportedStatuses = new[]
        {
            wsList.Cell(2, 9).GetString(),
            wsList.Cell(3, 9).GetString(),
            wsList.Cell(4, 9).GetString()
        };
        exportedStatuses.Should().Contain("Hoàn thành (Giao thành công)");
        exportedStatuses.Should().Contain("Đang vận chuyển / Chờ xử lý");
        exportedStatuses.Should().Contain("Đã hủy / Giao thất bại");

        // Verify Sheet 2 KPI summary values
        wsSummary.Cell(3, 2).GetValue<int>().Should().Be(3); // Tổng đơn
        wsSummary.Cell(4, 2).GetValue<int>().Should().Be(1); // Hoàn thành
        wsSummary.Cell(5, 2).GetValue<int>().Should().Be(1); // Đang vận chuyển
        wsSummary.Cell(6, 2).GetValue<int>().Should().Be(1); // Đã hủy / Giao thất bại

        // 3b. Push report to T3 Webhook with HMAC-SHA256 verification & SyncedToT3 flag update
        const string hmacSecret = "t3-partner-hmac-secret-2026";
        var syncOutcome = await exporter.SendDailyReportToT3Async(
            dateKey,
            webhookUrlOverride:    "https://partner-t3.example.com/webhook/boxphone",
            webhookSecretOverride: hmacSecret);

        syncOutcome.Success.Should().BeTrue();
        syncOutcome.WebhookSent.Should().BeTrue();
        capturedWebhookBody.Should().NotBeNullOrEmpty();

        string expectedHex = OrderExportAndT3Service.ComputeHmacSha256Hex(hmacSecret, capturedWebhookBody!);
        capturedSigHeader.Should().Be($"sha256={expectedHex}");

        using (var verifyScope = sp.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var syncedOrders = await db.ShopeeOrders.ToListAsync();
            syncedOrders.Should().OnlyContain(o => o.SyncedToT3,
                because: "all orders included in a successful T3 push must be marked SyncedToT3 = true");
        }
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
