// ===========================================================================
// BoxPhone.Tests.Audit — Round2AuditRemediationTests
//
// Explicit positive and negative verification tests covering Round 2 findings:
//   • BP-012: Legacy plaintext secret migration, fail-closed storage, file ACLs, Share redaction
//   • BP-013: RBAC policies (Admin/Operator/Customer/T3) + server-side device ownership scope
//   • BP-014 & BP-020: T3 channel separation, NotConfigured/Failed/Delivered, durable history & idempotency
//   • BP-015: Platform compliance (no identity spoofing), ResetPurpose, destructive confirmations
//   • BP-016: Account assignment history + preserved historical order attribution
//   • BP-017 & BP-019: Filtered vs full Excel export parity + SQLite pagination & KPI totals
//   • BP-018 & BP-021: 3-state readiness (READY/DEGRADED/NOT_READY) + native dependency probes
// ===========================================================================
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using BoxPhone.Application.Orders;
using BoxPhone.Application.Services;
using BoxPhone.Application.SessionReset;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Runtime.Actors;
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Services;
using BoxPhone.Shared.Abstractions;
using BoxPhone.Shared.Models;
using BoxPhone.Shared.Security;
using BoxPhone.Tests.Helpers;
using BoxPhone.Vision;

namespace BoxPhone.Tests.Audit;

public sealed class Round2AuditRemediationTests
{
    private const string AdminKey      = "r2-test-admin-key-very-strong-0001";
    private const string OperatorAKey  = "r2-test-op-a-key-very-strong-0002";
    private const string OperatorBKey  = "r2-test-op-b-key-very-strong-0003";
    private const string TestJwtSecret = "r2-test-jwt-signing-secret-minimum-32-chars!!";

    // =======================================================================
    // BP-012: Legacy Plaintext Migration, Fail-Closed Storage, ACLs & Share DTO
    // =======================================================================

    [Fact]
    public async Task BP012_LegacyPlaintextSecrets_MigrateTransactionally_FailClosedWhenUnavailable_AndRestrictFileAcls()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string workDir = Path.Combine(Path.GetTempPath(), $"bp-r2-bp012-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string dbPath    = Path.Combine(workDir, "legacy-test.db");
        string backupDir = Path.Combine(workDir, "backups");
        string cs        = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        string legacySharePlaintext = "legacy-share-token-" + Guid.NewGuid().ToString("N")[..10];
        string legacyProxyPlaintext = "legacy-proxy-secret-" + Guid.NewGuid().ToString("N")[..10];

        try
        {
            var cfg = new ConfigurationManager();
            cfg["ConnectionStrings:Default"] = cs;

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(cfg);
            services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(cs));
            services.AddSingleton<DatabaseMaintenanceService>();

            await using var sp = services.BuildServiceProvider();

            // Seed legacy unprotected rows BEFORE startup initializer runs
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.ShareLinks.Add(new ShareLinkEntity
                {
                    Id                = "legacy-s1",
                    SecretKey         = legacySharePlaintext,
                    SecretKeyHash     = string.Empty,
                    CustomerName      = "Legacy Buyer",
                    AllowedSerialsCsv = "DEV-L1",
                    AllowControl      = false,
                    IsActive          = true,
                    CreatedUtc        = DateTimeOffset.UtcNow
                });
                db.ProxyProfiles.Add(new ProxyProfileEntity
                {
                    Id         = "legacy-p1",
                    Name       = "Legacy Socks5",
                    Type       = "ExternalSocks5",
                    Host       = "127.0.0.1",
                    Port       = 10801,
                    Username   = "u1",
                    Password   = legacyProxyPlaintext,
                    CreatedUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }

            // 1. Fail closed if secure storage is unavailable
            using (ProxySecretProtector.OverrideSecureStorageAvailabilityForTests(false))
            {
                Action failInit = () => DatabaseInitializer.Initialize(
                    sp,
                    DeviceSessionResetOrchestrator.DefaultApprovedTemplateId,
                    DeviceSessionResetOrchestrator.FullReinstallTemplateId);
                failInit.Should().Throw<InvalidOperationException>();

                Action failProtect = () => ProxySecretProtector.Protect("secret-should-not-downgrade");
                failProtect.Should().Throw<InvalidOperationException>();

                using var checkScope = sp.CreateScope();
                var db = checkScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                (await db.ShareLinks.FindAsync("legacy-s1"))!.SecretKey.Should().Be(legacySharePlaintext);
            }

            // 2. When DPAPI is available, migrate both legacy rows transactionally & apply restrictive ACLs
            DatabaseInitializer.Initialize(
                sp,
                DeviceSessionResetOrchestrator.DefaultApprovedTemplateId,
                DeviceSessionResetOrchestrator.FullReinstallTemplateId);

            using (var verifyScope = sp.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                var s = await db.ShareLinks.AsNoTracking().SingleAsync(x => x.Id == "legacy-s1");
                var p = await db.ProxyProfiles.AsNoTracking().SingleAsync(x => x.Id == "legacy-p1");

                ProxySecretProtector.IsProtected(s.SecretKey).Should().BeTrue();
                ProxySecretProtector.Unprotect(s.SecretKey).Should().Be(legacySharePlaintext);
                s.SecretKeyHash.Should().Be(ProxySecretProtector.ComputeSha256Hex(legacySharePlaintext));

                ProxySecretProtector.IsProtected(p.Password).Should().BeTrue();
                ProxySecretProtector.Unprotect(p.Password).Should().Be(legacyProxyPlaintext);
            }

            AssertOwnerOnlyWindowsAcl(dbPath);

            // 3. Create verified backup and ensure owner-only ACL + no plaintext credential in backup
            var maint = sp.GetRequiredService<DatabaseMaintenanceService>();
            var backup = await maint.CreateBackupAsync(backupDir);
            backup.Success.Should().BeTrue();
            AssertOwnerOnlyWindowsAcl(backup.FilePath);

            SqliteConnection.ClearAllPools();
            byte[] rawBackupBytes = await File.ReadAllBytesAsync(backup.FilePath);
            string rawBackupAscii = Encoding.UTF8.GetString(rawBackupBytes);
            rawBackupAscii.Should().NotContain(legacySharePlaintext);
            rawBackupAscii.Should().NotContain(legacyProxyPlaintext);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BP012_ShareEndpoints_RedactSecretOnListAndUpdate_AndBlockDbDownloads()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = CreateClientWithKey(app, AdminKey);
        using var opA   = CreateClientWithKey(app, OperatorAKey);

        var createResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách VIP R2",
            serials      = new[] { "DEV-SCOPE-A" },
            allowControl = true,
            expireHours  = 12
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.OK);
        createResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        string shareId      = createDoc.RootElement.GetProperty("id").GetString()!;
        string initialKey   = createDoc.RootElement.GetProperty("secretKey").GetString()!;
        initialKey.Should().NotBeNullOrWhiteSpace();

        // List endpoint MUST NOT echo plaintext secret
        var listResp = await admin.GetAsync("/api/shares");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string listRaw = await listResp.Content.ReadAsStringAsync();
        listRaw.Should().NotContain(initialKey);
        listRaw.Should().Contain("\"hasSecret\":true");

        // Update endpoint MUST NOT echo plaintext secret
        var updResp = await admin.PutAsJsonAsync($"/api/shares/{shareId}", new { allowControl = false });
        updResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await updResp.Content.ReadAsStringAsync()).Should().NotContain(initialKey);

        // Explicit secret retrieval restricted to AdminOnly
        (await opA.GetAsync($"/api/shares/{shareId}/secret")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var secretResp = await admin.GetAsync($"/api/shares/{shareId}/secret");
        secretResp.StatusCode.Should().Be(HttpStatusCode.OK);
        secretResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        using var secretDoc = JsonDocument.Parse(await secretResp.Content.ReadAsStringAsync());
        secretDoc.RootElement.GetProperty("secretKey").GetString().Should().Be(initialKey);

        // Rotate secret generates a fresh credential & invalidates the old secret
        var rotResp = await admin.PostAsJsonAsync($"/api/shares/{shareId}/rotate-secret", new { });
        rotResp.StatusCode.Should().Be(HttpStatusCode.OK);
        rotResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        using var rotDoc = JsonDocument.Parse(await rotResp.Content.ReadAsStringAsync());
        string rotatedKey = rotDoc.RootElement.GetProperty("secretKey").GetString()!;
        rotatedKey.Should().NotBeNullOrWhiteSpace().And.NotBe(initialKey);

        using var guest = app.CreateClient();
        (await guest.GetAsync($"/api/customer/{shareId}/manifest?k={initialKey}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await guest.GetAsync($"/api/customer/{shareId}/manifest?k={rotatedKey}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Direct HTTP database & backup paths MUST be blocked (403)
        (await guest.GetAsync("/boxphone.db")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await guest.GetAsync("/backups/test.db")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // =======================================================================
    // BP-013: RBAC & Device-Level Ownership Scope (Positive & Negative Tests)
    // =======================================================================

    [Fact]
    public async Task BP013_RbacAndDeviceOwnership_EnforcedAcrossRestWebSocketAndSignalR()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        var supervisor = app.Services.GetRequiredService<DeviceActorSupervisor>();
        await supervisor.RegisterAsyncHelper(CreateMockActor("DEV-SCOPE-A"));
        await supervisor.RegisterAsyncHelper(CreateMockActor("DEV-SCOPE-B"));

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            db.Devices.AddRange(
                new DeviceEntity { Serial = "DEV-SCOPE-A", DisplayName = "Scope A" },
                new DeviceEntity { Serial = "DEV-SCOPE-B", DisplayName = "Scope B" });
            db.ShopeeOrders.AddRange(
                new ShopeeOrderEntity { OrderSn = "261203SCOPE00A", DeviceSerial = "DEV-SCOPE-A", AccountUsername = "acc_a", OrderDateKey = VietnamTimeHelper.GetTodayDateKey() },
                new ShopeeOrderEntity { OrderSn = "261203SCOPE00B", DeviceSerial = "DEV-SCOPE-B", AccountUsername = "acc_b", OrderDateKey = VietnamTimeHelper.GetTodayDateKey() });
            await db.SaveChangesAsync();
        }

        using var admin    = CreateClientWithKey(app, AdminKey);
        using var opA      = CreateClientWithKey(app, OperatorAKey); // Allowed: DEV-SCOPE-A
        using var opB      = CreateClientWithKey(app, OperatorBKey); // Allowed: DEV-SCOPE-B
        using var opEmpty  = CreateClientWithJwt(app, "op-unassigned", BoxPhoneRoles.Operator); // Fail closed when 0 allowed serials
        using var custJwt  = CreateClientWithJwt(app, "cust-1", BoxPhoneRoles.Customer, shareId: "s-1", allowedSerials: ["DEV-SCOPE-A"]);
        using var t3Jwt    = CreateClientWithJwt(app, "t3-1", BoxPhoneRoles.T3, t3DateFilter: VietnamTimeHelper.GetTodayDateKey());

        // 1. Admin CAN access administrative endpoints & both devices
        (await admin.GetAsync("/api/admin/database/integrity")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/api/proxies")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/api/shares")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/api/devices/DEV-SCOPE-A")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/api/devices/DEV-SCOPE-B")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Scoped Operator A CAN access DEV-SCOPE-A but NOT DEV-SCOPE-B or Admin endpoints
        (await opA.GetAsync("/api/devices/DEV-SCOPE-A")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await opA.GetAsync("/api/devices/DEV-SCOPE-A/auth-session")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await opA.GetAsync("/api/devices/DEV-SCOPE-B")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.GetAsync("/api/devices/DEV-SCOPE-B/diagnostics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/devices/DEV-SCOPE-B/auth-session/start", new { market = "VN" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/devices/DEV-SCOPE-B/reset-session", new { confirmed = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/devices/batch-reset-session", new { serials = new[] { "DEV-SCOPE-A", "DEV-SCOPE-B" }, confirmed = true }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Filtered collection listing sees ONLY DEV-SCOPE-A
        var opAList = JsonDocument.Parse(await (await opA.GetAsync("/api/devices")).Content.ReadAsStringAsync());
        opAList.RootElement.EnumerateArray().Select(x => x.GetProperty("serial").GetString()).Should().Equal("DEV-SCOPE-A");

        var opAOrders = JsonDocument.Parse(await (await opA.GetAsync($"/api/orders?date={VietnamTimeHelper.GetTodayDateKey()}")).Content.ReadAsStringAsync());
        opAOrders.RootElement.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("orderSn").GetString()).Should().Equal("261203SCOPE00A");
        (await opA.GetAsync($"/api/orders?date={VietnamTimeHelper.GetTodayDateKey()}&serial=DEV-SCOPE-B")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PutAsJsonAsync("/api/orders/261203SCOPE00B", new { t3ReconcileNote = "tamper" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Operator A CANNOT access AdminOnly routes
        (await opA.GetAsync("/api/admin/database/integrity")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/admin/database/backup", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/admin/database/prune", new { confirmed = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.GetAsync("/api/shares")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.GetAsync("/api/proxies")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/orders/t3-token", new { partnerName = "bad" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.DeleteAsync("/api/orders/261203SCOPE00A?confirm=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PutAsJsonAsync("/api/devices/DEV-SCOPE-A/session-policy", new { autoResetAfterOrderCaptured = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/devices/scan", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.PostAsJsonAsync("/api/devices/broadcast/rotate-ip", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await opA.DeleteAsync("/api/orders/t3-tokens/tok-none?confirm=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Operator with zero assigned serials MUST fail closed
        (await opEmpty.GetAsync("/api/devices/DEV-SCOPE-A")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var opEmptyList = JsonDocument.Parse(await (await opEmpty.GetAsync("/api/devices")).Content.ReadAsStringAsync());
        opEmptyList.RootElement.EnumerateArray().Should().BeEmpty();

        // 3. WS ticket preserves operator scope and rejects cross-device stream access
        var opTicketResp = await opB.PostAsJsonAsync("/api/auth/ws-ticket", new { });
        opTicketResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string opBTicket = JsonDocument.Parse(await opTicketResp.Content.ReadAsStringAsync()).RootElement.GetProperty("ticket").GetString()!;
        (await app.CreateClient().GetAsync($"/ws/stream/DEV-SCOPE-A?ws_ticket={opBTicket}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. Customer JWT and T3 JWT CANNOT invoke Admin/Operator routes or obtain WS tickets
        (await custJwt.GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await custJwt.GetAsync("/api/admin/database/integrity")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await custJwt.GetAsync("/api/shares")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await custJwt.PostAsJsonAsync("/api/auth/ws-ticket", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await custJwt.GetAsync("/api/t3/reconcile")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await custJwt.PostAsJsonAsync("/api/devices/batch-reset-session", new { serials = new[] { "DEV-SCOPE-A" }, confirmed = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await t3Jwt.GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await t3Jwt.GetAsync("/api/orders")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await t3Jwt.PostAsJsonAsync("/api/auth/ws-ticket", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await t3Jwt.GetAsync("/api/customer/s-1/manifest")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await t3Jwt.PostAsJsonAsync("/api/devices/batch-reset-session", new { serials = new[] { "DEV-SCOPE-A" }, confirmed = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Customer share link credential CANNOT authenticate against Admin/Operator APIs
        var custLinkResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "No Escalation Customer",
            serials      = new[] { "DEV-SCOPE-A" },
            allowControl = true,
            expireHours  = 4
        });
        custLinkResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string shareKey = JsonDocument.Parse(await custLinkResp.Content.ReadAsStringAsync()).RootElement.GetProperty("secretKey").GetString()!;
        using var shareEscalate = app.CreateClient();
        shareEscalate.DefaultRequestHeaders.Add("X-Api-Key", shareKey);
        (await shareEscalate.GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await shareEscalate.GetAsync("/api/admin/database/integrity")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task BP013_SignalRHubs_EnforceOperatorDeviceScope_AndRejectUnauthorizedJoinOrControl()
    {
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        supervisor.Register(CreateMockActor("DEV-SCOPE-A"));
        supervisor.Register(CreateMockActor("DEV-SCOPE-B"));

        var opPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "op-a"),
            new Claim(ClaimTypes.Role, BoxPhoneRoles.Operator),
            new Claim(BoxPhoneClaimTypes.AllowedSerials, "DEV-SCOPE-A")
        ], "TestAuth"));

        var hubCtx = Substitute.For<HubCallerContext>();
        hubCtx.User.Returns(opPrincipal);
        hubCtx.ConnectionId.Returns("conn-op-a");

        var deviceHub = new DeviceHub(supervisor, TestLoggerFactory.Create<DeviceHub>())
        {
            Context = hubCtx
        };

        var visibleSnapshots = await deviceHub.GetAllSnapshots();
        visibleSnapshots.Select(s => s.Serial).Should().Equal("DEV-SCOPE-A");

        await Assert.ThrowsAsync<HubException>(() => deviceHub.SendTouch("DEV-SCOPE-B", 0.5f, 0.5f, "begin"));
        await Assert.ThrowsAsync<HubException>(() => deviceHub.StartWorkflow("DEV-SCOPE-B", "wf", "{}"));
        await Assert.ThrowsAsync<HubException>(() => deviceHub.StopWorkflow("DEV-SCOPE-B"));
        await Assert.ThrowsAsync<HubException>(() => deviceHub.TriggerIpRotation("DEV-SCOPE-B"));
        await Assert.ThrowsAsync<HubException>(() => deviceHub.ResetCircuitBreaker("DEV-SCOPE-B"));

        var groups = Substitute.For<IGroupManager>();
        var telemetryHub = new TelemetryHub
        {
            Context = hubCtx,
            Groups  = groups
        };
        await telemetryHub.OnConnectedAsync();
        await groups.Received(1).AddToGroupAsync("conn-op-a", TelemetryHub.ScopeGroup("DEV-SCOPE-A"), Arg.Any<CancellationToken>());
        await groups.DidNotReceive().AddToGroupAsync("conn-op-a", TelemetryHub.FleetAllGroup, Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<HubException>(() => telemetryHub.JoinGroup("DEV-SCOPE-B"));
    }

    // =======================================================================
    // BP-014 & BP-020: T3 Delivery Separation & Durable History / Idempotency
    // =======================================================================

    [Fact]
    public async Task BP014_And_BP020_T3SyncSeparatesStatus_LogsDeliveryAndSupportsIdempotentFeedbackHistory()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        string today = VietnamTimeHelper.GetTodayDateKey();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            db.ShopeeOrders.Add(new ShopeeOrderEntity
            {
                OrderSn         = "261203T3SEP001",
                DeviceSerial    = "DEV-T3-01",
                AccountUsername = "acc_t3",
                OrderDateKey    = today,
                Status          = ShopeeOrderStatus.InTransit
            });
            await db.SaveChangesAsync();
        }

        // Case 1: No external delivery channel configured -> MUST NOT mark SyncedToT3 = true!
        var noChannelSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>());
        var notCfgOutcome = await noChannelSvc.SendDailyReportToT3Async(today, triggeredBy: "TestAdmin");
        notCfgOutcome.Success.Should().BeFalse();
        notCfgOutcome.ExternalChannelConfigured.Should().BeFalse();
        notCfgOutcome.DeliveryStatus.Should().Be(T3Statuses.NotConfigured);

        using (var verify1 = app.Services.CreateScope())
        {
            var db = verify1.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var ord = await db.ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203T3SEP001");
            ord.SyncedToT3.Should().BeFalse("orders must never appear synced when no external channel is configured");
            ord.T3DeliveryState.Should().Be(T3Statuses.NotConfigured);
            ord.T3ReconcileStatus.Should().Be(T3Statuses.NotConfigured);
            (await db.T3DeliveryHistories.AsNoTracking().CountAsync(h => h.OrderDateKey == today)).Should().Be(1);
        }

        // Case 2: Webhook fails / partial failure -> DeliveryStatus = Failed, SyncedToT3 = false
        var failHttp = new HttpClient(new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))));
        var failSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: failHttp);
        var failOutcome = await failSvc.SendDailyReportToT3Async(
            today,
            webhookUrlOverride: "https://t3-partner.example.com/hook",
            webhookSecretOverride: "r2-strong-webhook-secret-999999");
        failOutcome.Success.Should().BeFalse();
        failOutcome.DeliveryStatus.Should().Be(T3Statuses.Failed);

        using (var verify2 = app.Services.CreateScope())
        {
            var db = verify2.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var ord = await db.ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203T3SEP001");
            ord.SyncedToT3.Should().BeFalse();
            ord.T3DeliveryState.Should().Be(T3Statuses.Failed);
            (await db.T3DeliveryHistories.AsNoTracking().CountAsync(h => h.OrderDateKey == today)).Should().Be(2);
        }

        // Case 3: Partner feedback before delivery keeps delivery vs acknowledgment independent + preserves immutable history & idempotency
        using var admin = CreateClientWithKey(app, AdminKey);
        var tokResp = await admin.PostAsJsonAsync("/api/orders/t3-token", new { partnerName = "Partner R2", date = today, expireHours = 12 });
        tokResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string compositeToken = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;

        using var partner = app.CreateClient();
        var fbDispute1 = await partner.PostAsJsonAsync(
            $"/api/t3/reconcile/261203T3SEP001/feedback?token={Uri.EscapeDataString(compositeToken)}",
            new { decision = "Disputed", note = "Thiếu MVĐ", idempotencyKey = "idem-1" });
        fbDispute1.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await fbDispute1.Content.ReadAsStringAsync()).RootElement.GetProperty("deduplicated").GetBoolean().Should().BeFalse();

        // Duplicate idempotency retry -> deduplicated cleanly without adding a duplicate history row
        var fbDisputeDup = await partner.PostAsJsonAsync(
            $"/api/t3/reconcile/261203T3SEP001/feedback?token={Uri.EscapeDataString(compositeToken)}",
            new { decision = "Disputed", note = "Thiếu MVĐ", idempotencyKey = "idem-1" });
        fbDisputeDup.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await fbDisputeDup.Content.ReadAsStringAsync()).RootElement.GetProperty("deduplicated").GetBoolean().Should().BeTrue();

        // Second distinct partner feedback (Disputed -> Approved) appends audit row without overwriting prior dispute
        var fbApprove2 = await partner.PostAsJsonAsync(
            $"/api/t3/reconcile/261203T3SEP001/feedback?token={Uri.EscapeDataString(compositeToken)}",
            new { decision = "Approved", note = "Đã bổ sung MVĐ", idempotencyKey = "idem-2" });
        fbApprove2.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var verifyFb = app.Services.CreateScope())
        {
            var db = verifyFb.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var ord = await db.ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203T3SEP001");
            ord.T3AcknowledgmentState.Should().Be(T3Statuses.Approved);
            ord.T3DeliveryState.Should().Be(T3Statuses.Failed, "partner acknowledgment must not falsify channel delivery state");
            ord.SyncedToT3.Should().BeFalse();
        }

        // Case 4: Successful webhook delivery -> Delivered + SyncedToT3 = true + full order T3 timeline
        var okHttp = new HttpClient(new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var okSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: okHttp);
        var okOutcome = await okSvc.SendDailyReportToT3Async(
            today,
            webhookUrlOverride: "https://t3-partner.example.com/hook",
            webhookSecretOverride: "r2-strong-webhook-secret-999999");
        okOutcome.Success.Should().BeTrue();
        okOutcome.DeliveryStatus.Should().Be(T3Statuses.Delivered);

        var histResp = await admin.GetAsync("/api/orders/261203T3SEP001/t3-history");
        histResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var histDoc = JsonDocument.Parse(await histResp.Content.ReadAsStringAsync());
        histDoc.RootElement.GetProperty("t3DeliveryState").GetString().Should().Be(T3Statuses.Delivered);
        histDoc.RootElement.GetProperty("t3AcknowledgmentState").GetString().Should().Be(T3Statuses.Approved);
        histDoc.RootElement.GetProperty("feedbackHistory").GetArrayLength().Should().Be(2);
        histDoc.RootElement.GetProperty("deliveryHistory").GetArrayLength().Should().Be(3);

        var partnerHistResp = await partner.GetAsync($"/api/t3/reconcile/261203T3SEP001/history?token={Uri.EscapeDataString(compositeToken)}");
        partnerHistResp.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await partnerHistResp.Content.ReadAsStringAsync()).RootElement.GetProperty("history").GetArrayLength().Should().Be(2);

        // Case 5: Telegram-only failure -> Failed, SyncedToT3 = false
        const string validTgToken = "123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefgh";
        var tgFailHttp = new HttpClient(new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))));
        var tgFailSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: tgFailHttp);
        var tgFailOutcome = await tgFailSvc.SendDailyReportToT3Async(
            today,
            telegramTokenOverride: validTgToken,
            telegramChatOverride: "-100123456");
        tgFailOutcome.Success.Should().BeFalse();
        tgFailOutcome.DeliveryStatus.Should().Be(T3Statuses.Failed);
        tgFailOutcome.TelegramSent.Should().BeFalse();
        tgFailOutcome.WebhookSent.Should().BeFalse();
        using (var vTgFail = app.Services.CreateScope())
        {
            var ord = await vTgFail.ServiceProvider.GetRequiredService<BoxPhoneDbContext>().ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203T3SEP001");
            ord.SyncedToT3.Should().BeFalse();
            ord.T3DeliveryState.Should().Be(T3Statuses.Failed);
        }

        // Case 6: Telegram-only success -> Delivered, SyncedToT3 = true
        var tgOkHttp = new HttpClient(new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var tgOkSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: tgOkHttp);
        var tgOkOutcome = await tgOkSvc.SendDailyReportToT3Async(
            today,
            telegramTokenOverride: validTgToken,
            telegramChatOverride: "-100123456");
        tgOkOutcome.Success.Should().BeTrue();
        tgOkOutcome.DeliveryStatus.Should().Be(T3Statuses.Delivered);
        tgOkOutcome.TelegramSent.Should().BeTrue();
        tgOkOutcome.WebhookSent.Should().BeFalse();

        // Case 7: Partial failure (Telegram fails 500 while Webhook succeeds 200) -> MUST be Failed & SyncedToT3 = false
        var partialHttp = new HttpClient(new StubHttpHandler(req =>
            Task.FromResult(req.RequestUri!.Host.Contains("telegram", StringComparison.OrdinalIgnoreCase)
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK))));
        var partialSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: partialHttp);
        var partialOutcome = await partialSvc.SendDailyReportToT3Async(
            today,
            webhookUrlOverride: "https://t3-partner.example.com/hook",
            webhookSecretOverride: "r2-strong-webhook-secret-999999",
            telegramTokenOverride: validTgToken,
            telegramChatOverride: "-100123456");
        partialOutcome.Success.Should().BeFalse();
        partialOutcome.DeliveryStatus.Should().Be(T3Statuses.Failed);
        partialOutcome.TelegramSent.Should().BeFalse();
        partialOutcome.WebhookSent.Should().BeTrue();
        using (var vPartial = app.Services.CreateScope())
        {
            var ord = await vPartial.ServiceProvider.GetRequiredService<BoxPhoneDbContext>().ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203T3SEP001");
            ord.SyncedToT3.Should().BeFalse("partial delivery failure must not report SyncedToT3=true");
            ord.T3DeliveryState.Should().Be(T3Statuses.Failed);
        }

        // Case 8: Both Telegram and Webhook succeed -> Delivered & SyncedToT3 = true
        var bothOkSvc = new OrderExportAndT3Service(
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: okHttp);
        var bothOkOutcome = await bothOkSvc.SendDailyReportToT3Async(
            today,
            webhookUrlOverride: "https://t3-partner.example.com/hook",
            webhookSecretOverride: "r2-strong-webhook-secret-999999",
            telegramTokenOverride: validTgToken,
            telegramChatOverride: "-100123456");
        bothOkOutcome.Success.Should().BeTrue();
        bothOkOutcome.DeliveryStatus.Should().Be(T3Statuses.Delivered);
        bothOkOutcome.TelegramSent.Should().BeTrue();
        bothOkOutcome.WebhookSent.Should().BeTrue();
    }

    // =======================================================================
    // BP-015: Platform Compliance & Mandatory Confirmations
    // =======================================================================

    [Fact]
    public async Task BP015_PlatformCompliance_DisablesSpoofingDefaults_AndRequiresDestructiveConfirmations()
    {
        new ApprovedProfileTemplateEntity().RotateSsaidAndGaid.Should().BeFalse();

        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = CreateClientWithKey(app, AdminKey);

        // Seeded templates MUST NOT enable RotateSsaidAndGaid or anti-F00 claims
        var tplResp = JsonDocument.Parse(await (await admin.GetAsync("/api/session-reset/templates")).Content.ReadAsStringAsync());
        foreach (var tpl in tplResp.RootElement.GetProperty("templates").EnumerateArray())
        {
            tpl.GetProperty("rotateSsaidAndGaid").GetBoolean().Should().BeFalse();
            tpl.GetProperty("name").GetString()!.Should().NotContain("Chống F00");
        }

        // Creating or updating template with rotateSsaidAndGaid=true MUST be rejected (400)
        var createBadTpl = await admin.PostAsJsonAsync("/api/session-reset/templates", new
        {
            name = "unsafe-spoof",
            targetPackagesCsv = "com.shopee.vn",
            rotateSsaidAndGaid = true
        });
        createBadTpl.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var updDefaultBad = await admin.PutAsJsonAsync(
            $"/api/session-reset/templates/{DeviceSessionResetOrchestrator.DefaultApprovedTemplateId}",
            new { rotateSsaidAndGaid = true });
        updDefaultBad.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Destructive actions without confirmation MUST return 400 confirmationRequired
        (await admin.PostAsJsonAsync("/api/admin/database/prune", new { confirmed = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/devices/DEV-CONF-01/reset-session", new { resetPurpose = "PrivacyWipe" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/devices/batch-reset-session", new { serials = new[] { "DEV-CONF-01" } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Invalid ResetPurpose MUST fail closed (400)
        (await admin.PostAsJsonAsync("/api/devices/DEV-CONF-01/reset-session", new
        {
            confirmed    = true,
            resetPurpose = "BypassSecurity"
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Confirmed DB prune succeeds cleanly
        var pruneOk = await admin.PostAsJsonAsync("/api/admin/database/prune", new { confirmed = true });
        pruneOk.StatusCode.Should().Be(HttpStatusCode.OK);

        // Destructive T3 token and Workflow deletes also require explicit confirmation
        var t3TokResp = await admin.PostAsJsonAsync("/api/orders/t3-token", new { partnerName = "ToDelete", expireHours = 4 });
        t3TokResp.StatusCode.Should().Be(HttpStatusCode.OK);
        t3TokResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        string tokId = JsonDocument.Parse(await t3TokResp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        (await admin.DeleteAsync($"/api/orders/t3-tokens/{tokId}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.DeleteAsync($"/api/orders/t3-tokens/{tokId}?confirm=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var wfResp = await admin.PostAsJsonAsync("/api/workflows", new { name = "wf-del-check", targetApp = "com.example.qaapp", jsonContent = "{}" });
        wfResp.StatusCode.Should().Be(HttpStatusCode.Created);
        string wfId = JsonDocument.Parse(await wfResp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        (await admin.DeleteAsync($"/api/workflows/{wfId}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.DeleteAsync($"/api/workflows/{wfId}?confirm=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // =======================================================================
    // BP-016: Account Assignment History & Historical Order Preservation
    // =======================================================================

    [Fact]
    public async Task BP016_AccountHistory_PreservesTimelineAndHistoricalOrderAttributionAcrossReassignAndReset()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = CreateClientWithKey(app, AdminKey);

        // 1. Assign Account A + Customer Alpha, capture ORDER-A
        (await admin.PostAsJsonAsync("/api/orders/accounts", new
        {
            deviceSerial = "DEV-HIST-01",
            username     = "shopee_alpha",
            customerName = "Khách Alpha"
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var cap1 = await admin.PostAsJsonAsync("/api/orders/capture", new
        {
            deviceSerial = "DEV-HIST-01",
            text         = "261203HIST0001"
        });
        cap1.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Reassign Account B + Customer Beta, capture ORDER-B
        (await admin.PostAsJsonAsync("/api/orders/accounts", new
        {
            deviceSerial = "DEV-HIST-01",
            username     = "shopee_beta",
            customerName = "Khách Beta"
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var cap2 = await admin.PostAsJsonAsync("/api/orders/capture", new
        {
            deviceSerial = "DEV-HIST-01",
            text         = "261203HIST0002"
        });
        cap2.StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Unassign account cleanly
        (await admin.PostAsJsonAsync("/api/orders/accounts", new
        {
            deviceSerial = "DEV-HIST-01",
            username     = ""
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Verify immutable history timeline
        var histResp = await admin.GetAsync("/api/orders/accounts/history?serial=DEV-HIST-01");
        histResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var histArr = JsonDocument.Parse(await histResp.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToList();
        histArr.Count.Should().Be(3);
        histArr.Select(e => e.GetProperty("username").GetString()).Should().Contain(["shopee_alpha", "shopee_beta"]);
        histArr.Select(e => e.GetProperty("action").GetString()).Should().Contain(["Assigned", "Reassigned", "Unassigned"]);

        // Historical orders retain original account & customer attribution
        using var verify = app.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        var ord1 = await db.ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203HIST0001");
        var ord2 = await db.ShopeeOrders.AsNoTracking().SingleAsync(o => o.OrderSn == "261203HIST0002");
        ord1.AccountUsername.Should().Be("shopee_alpha");
        ord1.CustomerName.Should().Be("Khách Alpha");
        ord2.AccountUsername.Should().Be("shopee_beta");
        ord2.CustomerName.Should().Be("Khách Beta");
    }

    // =======================================================================
    // BP-017 & BP-019: Filtered vs Full Excel & SQLite Order Pagination
    // =======================================================================

    [Fact]
    public async Task BP017_And_BP019_OrdersPagination_And_ExcelExport_EnforceIdenticalSqliteFilters()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        string today = VietnamTimeHelper.GetTodayDateKey();
        var baseTime = DateTimeOffset.UtcNow.AddHours(-2);

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            for (int i = 1; i <= 12; i++)
            {
                bool isDev1   = i <= 8;
                bool isAlpha  = i <= 5;
                var status    = (i % 2 == 0) ? ShopeeOrderStatus.ConfirmedCompleted : ShopeeOrderStatus.InTransit;
                db.ShopeeOrders.Add(new ShopeeOrderEntity
                {
                    OrderSn         = $"261203PG{i:000000}",
                    TrackingNumber  = $"SPXVN{i:000000}",
                    CarrierCode     = "SPX",
                    DeviceSerial    = isDev1 ? "DEV-PG-1" : "DEV-PG-2",
                    AccountUsername = isAlpha ? "acc_alpha" : "acc_beta",
                    OrderDateKey    = today,
                    Status          = status,
                    IsFinalState    = status == ShopeeOrderStatus.ConfirmedCompleted,
                    CreatedUtc      = baseTime.AddMinutes(i)
                });
            }
            await db.SaveChangesAsync();
        }

        using var admin = CreateClientWithKey(app, AdminKey);

        // Page 1 & Page 2 of filtered query: DEV-PG-1 + acc_alpha + ConfirmedCompleted => items #2 and #4 (total = 2, pageSize = 1 -> 2 pages)
        string filterQs = $"date={today}&serial=DEV-PG-1&account=acc_alpha&status=ConfirmedCompleted";
        var p1Doc = JsonDocument.Parse(await (await admin.GetAsync($"/api/orders?{filterQs}&page=1&pageSize=1")).Content.ReadAsStringAsync());
        p1Doc.RootElement.GetProperty("pagination").GetProperty("totalCount").GetInt32().Should().Be(2);
        p1Doc.RootElement.GetProperty("pagination").GetProperty("totalPages").GetInt32().Should().Be(2);
        p1Doc.RootElement.GetProperty("items")[0].GetProperty("orderSn").GetString().Should().Be("261203PG000004");

        var p2Doc = JsonDocument.Parse(await (await admin.GetAsync($"/api/orders?{filterQs}&page=2&pageSize=1")).Content.ReadAsStringAsync());
        p2Doc.RootElement.GetProperty("items")[0].GetProperty("orderSn").GetString().Should().Be("261203PG000002");

        // Filtered Excel export MUST match ONLY the 2 filtered orders & document filter mode in Sheet 2
        var filteredXlsxResp = await admin.GetAsync($"/api/orders/export-excel?{filterQs}&scope=filtered");
        filteredXlsxResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var wbFiltered = new XLWorkbook(new MemoryStream(await filteredXlsxResp.Content.ReadAsByteArrayAsync())))
        {
            var ws1 = wbFiltered.Worksheet("DanhSachDonHang");
            var exported = Enumerable.Range(2, 2).Select(r => ws1.Cell(r, 2).GetString()).ToList();
            exported.Should().Equal("261203PG000004", "261203PG000002");
            ws1.Cell(4, 2).IsEmpty().Should().BeTrue();

            var ws2 = wbFiltered.Worksheet("TongHopTheoMay_TaiKhoan");
            ws2.Cell(3, 2).GetValue<int>().Should().Be(2);
            ws2.Cell(3, 5).GetString().Should().Contain("Filtered");
            ws2.Cell(4, 5).GetString().Should().Be("DEV-PG-1");
            ws2.Cell(5, 5).GetString().Should().Be("acc_alpha");
        }

        // Full daily Excel export explicitly requests scope=daily and exports all 12 rows
        var dailyXlsxResp = await admin.GetAsync($"/api/orders/export-excel?date={today}&scope=daily");
        dailyXlsxResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var wbDaily = new XLWorkbook(new MemoryStream(await dailyXlsxResp.Content.ReadAsByteArrayAsync())))
        {
            var ws2 = wbDaily.Worksheet("TongHopTheoMay_TaiKhoan");
            ws2.Cell(3, 2).GetValue<int>().Should().Be(12);
            ws2.Cell(3, 5).GetString().Should().Contain("Full Daily");
        }
    }

    // =======================================================================
    // BP-018 & BP-021: 3-State System Readiness & Dependency Verification
    // =======================================================================

    [Fact]
    public async Task BP018_And_BP021_SystemReadiness_DistinguishesReadyDegradedAndNotReady()
    {
        // Unit matrix for SystemReadinessEvaluator.EvaluateFromInput
        var healthyDb = new DatabaseIntegrityResult(true, "ok", "wal", 5000);
        var fullDeps = new List<NativeDependencyCheck>
        {
            new("OpenCvSharp", true, true, "Available"),
            new("OnnxRuntime", true, true, "Available"),
            new("FFmpeg 7.1 ABI", true, false, "Available"),
            new("YOLO ONNX Model", true, false, "Loaded"),
            new("PaddleOCR ONNX Model", true, false, "Loaded"),
            new("ADB", true, true, "Available"),
            new("scrcpy-server", true, true, "Available")
        };

        var readyReport = SystemReadinessEvaluator.EvaluateFromInput(new ReadinessProbeInput(
            healthyDb, HardwareEnabled: true, fullDeps, ConnectedDevices: 4,
            BackgroundServices: ["DeviceFleetManager"], FfmpegAvailable: true, YoloStubMode: false, PaddleOcrAvailable: true));
        readyReport.Status.Should().Be(SystemReadinessStates.Ready);
        readyReport.HttpStatusCode.Should().Be(200);
        readyReport.UnavailableFeatures.Should().BeEmpty();

        // Missing FFmpeg / YOLO stub mode -> MUST be DEGRADED, never READY
        var degradedDeps = fullDeps.Select(d => d.Name == "FFmpeg 7.1 ABI"
            ? d with { Available = false, Status = "Missing", Detail = "Missing avcodec-61" }
            : d).ToList();
        var degradedReport = SystemReadinessEvaluator.EvaluateFromInput(new ReadinessProbeInput(
            healthyDb, HardwareEnabled: false, degradedDeps, ConnectedDevices: 0,
            BackgroundServices: ["DeviceFleetManager"], FfmpegAvailable: false, YoloStubMode: true, PaddleOcrAvailable: false));
        degradedReport.Status.Should().Be(SystemReadinessStates.Degraded);
        degradedReport.HttpStatusCode.Should().Be(200);
        degradedReport.UnavailableFeatures.Should().Contain(u => u.Contains("FFmpeg", StringComparison.OrdinalIgnoreCase));

        // HardwareEnabled + missing scrcpy-server -> NOT_READY (503)
        var missingScrcpyDeps = fullDeps.Select(d => d.Name == "scrcpy-server"
            ? d with { Available = false, Status = "Missing", Detail = "Missing scrcpy-server" }
            : d).ToList();
        var notReadyHw = SystemReadinessEvaluator.EvaluateFromInput(new ReadinessProbeInput(
            healthyDb, HardwareEnabled: true, missingScrcpyDeps, ConnectedDevices: 0,
            BackgroundServices: ["DeviceFleetManager"], FfmpegAvailable: true, YoloStubMode: false, PaddleOcrAvailable: true));
        notReadyHw.Status.Should().Be(SystemReadinessStates.NotReady);
        notReadyHw.HttpStatusCode.Should().Be(503);

        // Unhealthy DB -> NOT_READY (503)
        var notReadyDb = SystemReadinessEvaluator.EvaluateFromInput(new ReadinessProbeInput(
            new DatabaseIntegrityResult(false, "corrupt", "wal", 5000), HardwareEnabled: false, fullDeps, 0,
            BackgroundServices: ["DeviceFleetManager"], FfmpegAvailable: true, YoloStubMode: false, PaddleOcrAvailable: true));
        notReadyDb.Status.Should().Be(SystemReadinessStates.NotReady);
        notReadyDb.HttpStatusCode.Should().Be(503);

        // Live WebApplicationFactory integration check on /health/ready & /api/system/dependencies
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var anon = app.CreateClient();
        var liveReady = await anon.GetAsync("/health/ready");
        liveReady.StatusCode.Should().Be(HttpStatusCode.OK);
        var doc = JsonDocument.Parse(await liveReady.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("status").GetString().Should().BeOneOf(SystemReadinessStates.Ready, SystemReadinessStates.Degraded);
        doc.RootElement.GetProperty("vision").GetProperty("yoloStubMode").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("status").GetString().Should().Be(SystemReadinessStates.Degraded,
            because: "host environment lacks ONNX models and/or FFmpeg so readiness must report DEGRADED rather than READY");

        (await anon.GetAsync("/api/system/dependencies")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var opA = CreateClientWithKey(app, OperatorAKey);
        (await opA.GetAsync("/api/system/dependencies")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // =======================================================================
    // Helpers
    // =======================================================================

    private static async Task<(SqliteConnection Conn, WebApplicationFactory<Program> App)> CreateIsolatedAppAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var baseFactory = new WebApplicationFactory<Program>();
        var app = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("BoxPhone:HardwareEnabled", "false");
            builder.UseSetting("Jwt:Key", TestJwtSecret);
            builder.UseSetting("Auth:ApiKey", AdminKey);
            builder.UseSetting("Auth:Operators:0:Name", "operator-a");
            builder.UseSetting("Auth:Operators:0:ApiKey", OperatorAKey);
            builder.UseSetting("Auth:Operators:0:AllowedSerials", "DEV-SCOPE-A");
            builder.UseSetting("Auth:Operators:1:Name", "operator-b");
            builder.UseSetting("Auth:Operators:1:ApiKey", OperatorBKey);
            builder.UseSetting("Auth:Operators:1:AllowedSerials", "DEV-SCOPE-B");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(conn));
            });
        });

        using var scope = app.Services.CreateScope();
        DatabaseInitializer.Initialize(
            scope.ServiceProvider,
            DeviceSessionResetOrchestrator.DefaultApprovedTemplateId,
            DeviceSessionResetOrchestrator.FullReinstallTemplateId);

        return (conn, app);
    }

    private static HttpClient CreateClientWithKey(WebApplicationFactory<Program> app, string apiKey)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    private static HttpClient CreateClientWithJwt(
        WebApplicationFactory<Program> app,
        string name,
        string role,
        string? shareId = null,
        string? t3DateFilter = null,
        string[]? allowedSerials = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, name),
            new(ClaimTypes.Role, role)
        };
        if (!string.IsNullOrWhiteSpace(shareId))
            claims.Add(new Claim(BoxPhoneClaimTypes.ShareId, shareId));
        if (!string.IsNullOrWhiteSpace(t3DateFilter))
            claims.Add(new Claim(BoxPhoneClaimTypes.T3DateFilter, t3DateFilter));
        if (allowedSerials is { Length: > 0 })
            claims.Add(new Claim(BoxPhoneClaimTypes.AllowedSerials, string.Join(',', allowedSerials)));

        var creds = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret)),
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);

        string jwt = new JwtSecurityTokenHandler().WriteToken(token);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private static DeviceActor CreateMockActor(string serial)
    {
        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "QA Phone", "Mock", 1080, 2340, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        actor.MarkBootstrapped();
        return actor;
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOwnerOnlyWindowsAcl(string filePath)
    {
        var fi = new FileInfo(filePath);
        var sec = fi.GetAccessControl();
        sec.AreAccessRulesProtected.Should().BeTrue("file permissions must disable inheritance");
        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        rules.Should().NotContain(r => r.IdentityReference.Equals(usersSid) || r.IdentityReference.Equals(worldSid));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}

internal static class SupervisorTestExtensions
{
    public static Task RegisterAsyncHelper(this DeviceActorSupervisor supervisor, DeviceActor actor)
    {
        supervisor.Register(actor);
        return Task.CompletedTask;
    }
}
