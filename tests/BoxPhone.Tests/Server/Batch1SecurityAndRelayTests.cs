using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BoxPhone.Application.Orders;
using BoxPhone.Application.Services;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Auth;
using BoxPhone.Tests.Helpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BoxPhone.Tests.Server;

public sealed class Batch1SecurityAndRelayTests
{
    private static async Task<(SqliteConnection DbConn, WebApplicationFactory<Program> App)> CreateIsolatedAppAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var baseFactory = new WebApplicationFactory<Program>();
        var app = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(conn));
            });
        });

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        await db.Database.EnsureCreatedAsync();

        return (conn, app);
    }

    [Fact]
    public void OrderProofDirectory_NeverResolvesInsideWwwroot()
    {
        string wwwroot = Path.Combine(Path.GetTempPath(), "boxphone-test", "wwwroot");
        string resolved = OrderCaptureCoordinator.ResolveOrderProofsDirectory(wwwroot);
        resolved.Should().NotContain("wwwroot");
        resolved.Should().EndWith(Path.Combine("data", "order-proofs"));
    }

    [Fact]
    public async Task RefreshVideo_IdorForUnauthorizedSerial_Returns403()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var createResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách A",
            serials = new[] { "DEV-ALLOWED-01" },
            allowControl = false,
            expireHours = 2
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var shareDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        string shareId = shareDoc.RootElement.GetProperty("id").GetString()!;
        string secret  = shareDoc.RootElement.GetProperty("secretKey").GetString()!;

        using var guest = app.CreateClient();
        var idorResp = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/action/DEV-VICTIM-99?k={Uri.EscapeDataString(secret)}",
            new { type = "refresh-video" });
        idorResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var okResp = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/action/DEV-ALLOWED-01?k={Uri.EscapeDataString(secret)}",
            new { type = "refresh-video" });
        okResp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OrderProofs_DirectStaticPathBlocked_AndApiProofEnforcesAuthAndDateScope()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        // Direct /order-proofs/* path must be blocked even with admin header
        var staticAttempt = await admin.GetAsync("/order-proofs/261126PROOF01.jpg");
        staticAttempt.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Seed proof file in server contentRoot/data/order-proofs
        var env = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        string proofDir = OrderCaptureCoordinator.ResolveOrderProofsDirectory(Path.Combine(env.ContentRootPath, "data"));
        Directory.CreateDirectory(proofDir);
        string proofPath = Path.Combine(proofDir, "261126PROOF01.jpg");
        await File.WriteAllBytesAsync(proofPath, [0xFF, 0xD8, 0xFF, 0xD9]);

        try
        {
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                db.ShopeeOrders.Add(new ShopeeOrderEntity
                {
                    OrderSn = "261126PROOF01",
                    DeviceSerial = "SN-PROOF-1",
                    OrderDateKey = "2026-11-26",
                    ProofImagePath = "/api/orders/proof/261126PROOF01.jpg"
                });
                await db.SaveChangesAsync();
            }

            // Anonymous /api/orders/proof/* is unauthorized
            using var anon = app.CreateClient();
            (await anon.GetAsync("/api/orders/proof/261126PROOF01.jpg")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await anon.GetAsync("/api/t3/proof/261126PROOF01.jpg")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // Admin can fetch proof image
            var adminProofResp = await admin.GetAsync("/api/orders/proof/261126PROOF01.jpg");
            adminProofResp.StatusCode.Should().Be(HttpStatusCode.OK);

            // T3 token locked to wrong date is denied proof of another date
            var wrongDateTokResp = await admin.PostAsJsonAsync("/api/orders/t3-token", new
            {
                partnerName = "Other Day",
                date = "2026-11-25",
                expireHours = 2
            });
            using var wrongDoc = JsonDocument.Parse(await wrongDateTokResp.Content.ReadAsStringAsync());
            string wrongToken = wrongDoc.RootElement.GetProperty("token").GetString()!;

            var t3Denied = await anon.GetAsync($"/api/t3/proof/261126PROOF01.jpg?token={Uri.EscapeDataString(wrongToken)}");
            t3Denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // T3 token locked to matching date is allowed
            var matchDateTokResp = await admin.PostAsJsonAsync("/api/orders/t3-token", new
            {
                partnerName = "Matching Day",
                date = "2026-11-26",
                expireHours = 2
            });
            using var matchDoc = JsonDocument.Parse(await matchDateTokResp.Content.ReadAsStringAsync());
            string matchToken = matchDoc.RootElement.GetProperty("token").GetString()!;

            var t3Allowed = await anon.GetAsync($"/api/t3/proof/261126PROOF01.jpg?token={Uri.EscapeDataString(matchToken)}");
            t3Allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            if (File.Exists(proofPath)) File.Delete(proofPath);
        }
    }

    [Fact]
    public async Task WsTicket_IsRejectedOnRestApiEndpoints_AndRemainsAvailable()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var tickResp = await admin.PostAsync("/api/auth/ws-ticket", null);
        tickResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var tickDoc = JsonDocument.Parse(await tickResp.Content.ReadAsStringAsync());
        string ticket = tickDoc.RootElement.GetProperty("ticket").GetString()!;

        using var unauth = app.CreateClient();
        var restAttempt = await unauth.GetAsync($"/api/devices?ws_ticket={Uri.EscapeDataString(ticket)}");
        restAttempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Ticket was NOT consumed by the rejected REST call and still succeeds once on WS/SignalR auth
        WsTicketStore.TryConsumeTicket(ticket).Should().BeTrue();
    }

    [Fact]
    public async Task T3Feedback_RejectsInvalidDecisionWith400()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        await admin.PostAsJsonAsync("/api/orders/capture", new
        {
            deviceSerial = "SN-DEC-01",
            text = "261126DECISION"
        });

        var tokResp = await admin.PostAsJsonAsync("/api/orders/t3-token", new { partnerName = "Audit T3", expireHours = 2 });
        using var tokDoc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync());
        string token = tokDoc.RootElement.GetProperty("token").GetString()!;

        using var partner = app.CreateClient();
        var badDecisionResp = await partner.PostAsJsonAsync(
            $"/api/t3/reconcile/261126DECISION/feedback?token={Uri.EscapeDataString(token)}",
            new { decision = "ApproovedTypo", note = "typo" });
        badDecisionResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void SecretGuard_RejectsPlaceholderT3WebhookSecret_WhenWebhookUrlConfigured()
    {
        string jwt = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
        string api = "bp-" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));

        SecretGuard.Validate(jwt, api, "CHANGE_THIS_T3_HMAC_SECRET", "https://t3.example.com/hook")
            .Should().Contain("WebhookSecret");

        SecretGuard.Validate(jwt, api, "boxphone-t3-default-hmac-key", "https://t3.example.com/hook")
            .Should().Contain("WebhookSecret");

        SecretGuard.Validate(jwt, api, "strong-production-t3-hmac-secret-1234", "https://t3.example.com/hook")
            .Should().BeNull();
    }

    [Fact]
    public void PublicShareTunnelService_EnforcesExpiryAndKicksViewersSafely()
    {
        using var svc = new PublicShareTunnelService(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<PublicShareTunnelService>());

        var future = DateTimeOffset.UtcNow.AddMinutes(5);
        svc.SyncSharePermission("s1", isActive: true, isExpired: false, allowControl: true, expiresUtc: future);
        var kickTok = svc.RegisterViewerConnection("s1", initialAllowControl: true);
        svc.IsControlAllowed("s1").Should().BeTrue();
        kickTok.IsCancellationRequested.Should().BeFalse();

        // Simulate expiry
        svc.SyncSharePermission("s1", isActive: true, isExpired: false, allowControl: true, expiresUtc: DateTimeOffset.UtcNow.AddSeconds(-1));
        svc.IsControlAllowed("s1").Should().BeFalse();
        kickTok.IsCancellationRequested.Should().BeTrue();

        svc.UnregisterViewerConnection("s1");
        svc.GetViewerCount("s1").Should().Be(0);
    }
}
