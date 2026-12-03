// ===========================================================================
// BoxPhone.Tests.Audit — FullAuditRemediationTests
//
// Verifies every P0/P1/P2 audit remediation cleanly without live Shopee
// or hardware USB side effects:
//   1. Build hygiene: no global NU1902/NU1903 suppressions, minimal Unsafe scope
//   2. Per-device control lease exclusivity across REST, Share links, & DeviceHub
//   3. Workflow / SignalR bypass protection during active OTP or F00/F01 blocks
//   4. Share secret encryption at rest + SSRF guard on /viewer-config + serial filters
//   5. DatabaseMaintenanceService: integrity check, WAL backup, corrupt rejection,
//      verified restore, and transactional retention pruning
//   6. Vision calibration & lifecycle safety (Softmax OCR confidence + H264 dispose)
//   7. T3 partner webhook deliveryId/timestamp replay headers signed by HMAC-SHA256
//   8. Health liveness/readiness probes and admin database API endpoints
// ===========================================================================
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Hubs;
using BoxPhone.Tests.Helpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BoxPhone.Tests.Audit;

public sealed class FullAuditRemediationTests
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

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BoxPhone.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate BoxPhone.slnx from test output.");
    }

    // -----------------------------------------------------------------------
    // 1. BP-001 & BP-011 Build & Supply-Chain Hygiene
    // -----------------------------------------------------------------------

    [Fact]
    public void BuildConfig_EnablesNuGetAudit_AndScopesUnsafeToVisionOnly()
    {
        string root = FindRepoRoot();

        string props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        props.Should().Contain("<NuGetAudit>true</NuGetAudit>");
        props.Should().NotContain("NU1902");
        props.Should().NotContain("NU1903");

        string[] nonVisionProjects =
        [
            "src/BoxPhone.Shared/BoxPhone.Shared.csproj",
            "src/BoxPhone.Server/BoxPhone.Server.csproj",
            "src/BoxPhone.Application/BoxPhone.Application.csproj",
            "src/BoxPhone.Runtime/BoxPhone.Runtime.csproj",
            "src/BoxPhone.Android/BoxPhone.Android.csproj",
            "src/BoxPhone.Networking/BoxPhone.Networking.csproj",
            "src/BoxPhone.Infrastructure/BoxPhone.Infrastructure.csproj"
        ];

        foreach (string rel in nonVisionProjects)
        {
            string xml = File.ReadAllText(Path.Combine(root, rel));
            xml.Should().NotContain("AllowUnsafeBlocks", because: $"{rel} should not enable unsafe blocks");
            xml.Should().NotContain("<LangVersion>preview</LangVersion>", because: $"{rel} should use stable C# LTS");
        }

        string visionXml = File.ReadAllText(Path.Combine(root, "src/BoxPhone.Vision/BoxPhone.Vision.csproj"));
        visionXml.Should().Contain("<AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
        visionXml.Should().NotContain("<LangVersion>preview</LangVersion>");
    }

    // -----------------------------------------------------------------------
    // 2. DeviceControlLeaseManager & Exclusive Multi-User Locking
    // -----------------------------------------------------------------------

    [Fact]
    public void DeviceControlLeaseManager_EnforcesExclusiveLock_Takeover_AndTtlExpiry()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var leases = new DeviceControlLeaseManager(() => now);

        leases.CanControl("DEV-01", "op-b").Should().BeTrue("no active lock yet");

        var acqA = leases.Acquire("DEV-01", "op-a", "Operator", TimeSpan.FromMinutes(2));
        acqA.Allowed.Should().BeTrue();
        acqA.StatusCode.Should().Be(200);
        acqA.Lease.HolderId.Should().Be("op-a");

        leases.CanControl("DEV-01", "op-a").Should().BeTrue();
        leases.CanControl("DEV-01", "op-b").Should().BeFalse();

        // Second operator blocked with 423 Locked unless forceTakeover=true
        var acqB = leases.Acquire("DEV-01", "op-b", "Operator", TimeSpan.FromMinutes(2));
        acqB.Allowed.Should().BeFalse();
        acqB.StatusCode.Should().Be(423);

        // Wrong holder cannot release without force
        var wrongRelease = leases.Release("DEV-01", "op-b", force: false);
        wrongRelease.Allowed.Should().BeFalse();
        wrongRelease.StatusCode.Should().Be(409);

        // Force takeover transfers ownership cleanly
        var takeover = leases.Acquire("DEV-01", "op-b", "Operator", TimeSpan.FromSeconds(30), forceTakeover: true);
        takeover.Allowed.Should().BeTrue();
        leases.CanControl("DEV-01", "op-a").Should().BeFalse();
        leases.CanControl("DEV-01", "op-b").Should().BeTrue();

        // Advance clock past 30s TTL — lease expires automatically
        now = now.AddSeconds(31);
        leases.CanControl("DEV-01", "op-a").Should().BeTrue();
        leases.GetSnapshot("DEV-01").IsLocked.Should().BeFalse();
    }

    [Fact]
    public async Task ControlLock_Api_BlocksConcurrentOperatorAndCustomerShare_UntilReleased()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var opA = app.CreateClient();
        opA.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");
        opA.DefaultRequestHeaders.Add("X-Operator-Id", "operator-alice");

        using var opB = app.CreateClient();
        opB.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");
        opB.DefaultRequestHeaders.Add("X-Operator-Id", "operator-bob");

        // Create a writable customer share for DEV-LOCK-01
        var shareResp = await opA.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách Test Lock",
            serials      = new[] { "DEV-LOCK-01" },
            allowControl = true,
            expireHours  = 1
        });
        shareResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var shareDoc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync());
        string shareId = shareDoc.RootElement.GetProperty("id").GetString()!;
        string secret  = shareDoc.RootElement.GetProperty("secretKey").GetString()!;

        // Operator Alice acquires exclusive control lock on DEV-LOCK-01
        var lockResp = await opA.PostAsJsonAsync("/api/devices/DEV-LOCK-01/control-lock", new
        {
            ttlSeconds = 120
        });
        lockResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Operator Bob attempts paste/key -> blocked 423 Locked
        var bobPaste = await opB.PostAsJsonAsync("/api/devices/DEV-LOCK-01/paste", new { text = "hello" });
        ((int)bobPaste.StatusCode).Should().Be(423);

        var bobKey = await opB.PostAsJsonAsync("/api/devices/DEV-LOCK-01/key", new { keyCode = 4 });
        ((int)bobKey.StatusCode).Should().Be(423);

        // Customer share viewer attempts control key action -> blocked 423 Locked
        using var guest = app.CreateClient();
        var guestAction = await guest.PostAsJsonAsync(
            $"/api/customer/{shareId}/action/DEV-LOCK-01?k={Uri.EscapeDataString(secret)}",
            new { type = "key", keyCode = 4 });
        ((int)guestAction.StatusCode).Should().Be(423);

        // Operator Alice releases lock -> Bob's paste reaches control check cleanly (404 not active scrcpy, NOT 423!)
        var releaseResp = await opA.DeleteAsync("/api/devices/DEV-LOCK-01/control-lock");
        releaseResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var bobAfterRelease = await opB.PostAsJsonAsync("/api/devices/DEV-LOCK-01/paste", new { text = "hello" });
        ((int)bobAfterRelease.StatusCode).Should().Be(404);
    }

    // -----------------------------------------------------------------------
    // 3. WorkflowTools & DeviceHub Bypass Guards During OTP / F00 Block
    // -----------------------------------------------------------------------

    [Fact]
    public async Task WorkflowToolRun_And_DeviceHub_BlockExecution_WhenAuthSessionBlockedOrSerialInvalid()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            db.Workflows.Add(new WorkflowDefinitionEntity
            {
                Id          = "wf-audit-1",
                Name        = "wf-audit-1",
                TargetApp   = "shopee",
                JsonContent = """{"name":"wf-audit-1","steps":[{"op":"wait","ms":50}]}"""
            });
            await db.SaveChangesAsync();
        }

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        // Start OTP session on AUTH-WF-01 (puts device into active OTP / automation-blocked state)
        var startAuth = await admin.PostAsJsonAsync("/api/devices/AUTH-WF-01/auth-session/start", new
        {
            accountHint = "0988111222",
            market      = "VN"
        });
        startAuth.StatusCode.Should().Be(HttpStatusCode.OK);

        // Attempt to start workflow via /api/workflow-tools/run -> MUST return 409 Conflict & list AUTH-WF-01 in blockedByAuthOrLock
        var runResp = await admin.PostAsJsonAsync("/api/workflow-tools/run", new
        {
            workflowId = "wf-audit-1",
            serials    = new[] { "AUTH-WF-01" }
        });
        runResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var runDoc = JsonDocument.Parse(await runResp.Content.ReadAsStringAsync());
        runDoc.RootElement.GetProperty("blockedByAuthOrLock").EnumerateArray()
            .Select(e => e.GetString())
            .Should().Contain("AUTH-WF-01");

        // Invalid serial in /api/workflow-tools/run -> MUST return 400 BadRequest
        var badSerialRun = await admin.PostAsJsonAsync("/api/workflow-tools/run", new
        {
            workflowId = "wf-audit-1",
            serials    = new[] { "../bad serial" }
        });
        badSerialRun.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Verify DeviceHub enforces auth block and serial check too
        var supervisor = app.Services.GetRequiredService<DeviceActorSupervisor>();
        var authMgr    = app.Services.GetRequiredService<ShopeeAuthSessionManager>();
        var leases     = app.Services.GetRequiredService<DeviceControlLeaseManager>();
        var hub = new DeviceHub(supervisor, TestLoggerFactory.Create<DeviceHub>(), authMgr, leases);

        var blockedHubCall = async () => await hub.StartWorkflow("AUTH-WF-01", "wf-audit-1", "{}");
        await blockedHubCall.Should().ThrowAsync<HubException>();

        var badSerialHubCall = async () => await hub.StartWorkflow("bad;id", "wf-audit-1", "{}");
        await badSerialHubCall.Should().ThrowAsync<HubException>();

        var rotateDuringOtpCall = async () => await hub.TriggerIpRotation("AUTH-WF-01");
        await rotateDuringOtpCall.Should().ThrowAsync<HubException>();
    }

    // -----------------------------------------------------------------------
    // 4. Share Secret Encryption at Rest, Viewer SSRF Guard & Order Serial Validation
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ShareEndpoints_EncryptSecretAtRest_EnforceViewerSsrfGuard_AndValidateSerials()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        var createResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "Khách Encrypted",
            serials      = new[] { "DEV-SEC-01" },
            allowControl = false,
            expireHours  = 4
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var shareDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        string shareId = shareDoc.RootElement.GetProperty("id").GetString()!;
        string secret  = shareDoc.RootElement.GetProperty("secretKey").GetString()!;

        // Database column SecretKey must be DPAPI-encrypted (not raw plaintext), while hash validates viewer manifest!
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var row = await db.ShareLinks.AsNoTracking().SingleAsync(s => s.Id == shareId);
            row.SecretKey.Should().NotBe(secret);
            row.SecretKey.Should().StartWith("dpapi:v1:");
            ProxySecretProtector.Unprotect(row.SecretKey).Should().Be(secret);
        }

        using var guest = app.CreateClient();
        var manifestResp = await guest.GetAsync($"/api/customer/{shareId}/manifest?k={Uri.EscapeDataString(secret)}");
        manifestResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // SSRF / dangerous scheme rejection on /api/shares/viewer-config
        var badScheme = await admin.PostAsJsonAsync("/api/shares/viewer-config", new { viewerBaseUrl = "javascript:alert(1)" });
        badScheme.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var metadataSsrf = await admin.PostAsJsonAsync("/api/shares/viewer-config", new { viewerBaseUrl = "http://169.254.169.254/latest" });
        metadataSsrf.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badSerialOrderAcc = await admin.PostAsJsonAsync("/api/orders/accounts", new { deviceSerial = "bad;serial", username = "shop" });
        badSerialOrderAcc.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badSerialCapture = await admin.PostAsJsonAsync("/api/orders/capture", new { deviceSerial = "../escape", text = "261126ABCD1234" });
        badSerialCapture.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // -----------------------------------------------------------------------
    // 5. DatabaseMaintenanceService: WAL Check, Backup, Corrupt Reject, Restore, Prune
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DatabaseMaintenance_CreatesVerifiedBackup_RejectsCorruptBackup_Restores_AndPrunes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"boxphone-maint-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath     = Path.Combine(tempDir, "boxphone.db");
        string backupDir  = Path.Combine(tempDir, "backups");
        string connString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = connString
                })
                .Build());
            services.AddSingleton<SqliteWalInterceptor>();
            services.AddDbContext<BoxPhoneDbContext>((sp, opts) =>
                opts.UseSqlite(connString).AddInterceptors(sp.GetRequiredService<SqliteWalInterceptor>()));
            services.AddSingleton<DatabaseMaintenanceService>();

            await using var provider = services.BuildServiceProvider();
            var maint = provider.GetRequiredService<DatabaseMaintenanceService>();

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                await db.Database.EnsureCreatedAsync();

                var now = DateTimeOffset.UtcNow;
                db.Devices.Add(new DeviceEntity { Serial = "BACKUP-DEV-01", Model = "SM-N960F" });
                db.IpHistory.AddRange(
                    new IpHistoryEntity { DeviceSerial = "BACKUP-DEV-01", Ip = "1.1.1.1", TimestampUtc = now.AddDays(-60) },
                    new IpHistoryEntity { DeviceSerial = "BACKUP-DEV-01", Ip = "2.2.2.2", TimestampUtc = now });
                db.T3ReconcileTokens.AddRange(
                    new T3ReconcileTokenEntity { Id = "t3-old", PartnerName = "Old", TokenHash = "h1", ExpiresUtc = now.AddDays(-15) },
                    new T3ReconcileTokenEntity { Id = "t3-new", PartnerName = "New", TokenHash = "h2", ExpiresUtc = now.AddDays(5) });
                await db.SaveChangesAsync();
            }

            var integrity = await maint.CheckIntegrityAsync();
            integrity.Healthy.Should().BeTrue();
            integrity.QuickCheckResult.Should().Be("ok");
            integrity.JournalMode.Should().Be("wal");

            var backup = await maint.CreateBackupAsync(backupDir);
            backup.Success.Should().BeTrue();
            File.Exists(backup.FilePath).Should().BeTrue();
            backup.SizeBytes.Should().BeGreaterThan(0);

            // Mutate DB after backup, then verify corrupt backup is rejected cleanly
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                await db.Devices.Where(d => d.Serial == "BACKUP-DEV-01").ExecuteDeleteAsync();
            }

            string corruptFile = Path.Combine(tempDir, "corrupt.db");
            await File.WriteAllTextAsync(corruptFile, "NOT A SQLITE DATABASE");
            var corruptAct = async () => await maint.RestoreFromBackupAsync(corruptFile, dbPath);
            // SQLite throws SqliteException ("file is not a database") when inspecting corrupt bytes —
            // either explicit false return or SqliteException must block overwriting live DB!
            bool liveDeletedRowStillMissing = true;
            try
            {
                var res = await corruptAct();
                res.Success.Should().BeFalse();
            }
            catch (SqliteException)
            {
                // Expected SQLite integrity rejection before touching live DB
            }

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                liveDeletedRowStillMissing = !(await db.Devices.AnyAsync(d => d.Serial == "BACKUP-DEV-01"));
            }
            liveDeletedRowStillMissing.Should().BeTrue("corrupt backup must never overwrite target database");

            // Restore from verified backup -> original BACKUP-DEV-01 returns!
            var restored = await maint.RestoreFromBackupAsync(backup.FilePath, dbPath);
            restored.Success.Should().BeTrue();

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                (await db.Devices.AnyAsync(d => d.Serial == "BACKUP-DEV-01")).Should().BeTrue();
            }

            // Retention pruning removes expired rows and keeps active ones
            var pruned = await maint.PruneExpiredDataAsync(ipHistoryRetentionDays: 30, resetAuditRetentionDays: 90, expiredTokenGraceDays: 7);
            pruned.DeletedIpHistory.Should().Be(1);
            pruned.DeletedExpiredT3Tokens.Should().Be(1);

            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
                (await db.IpHistory.CountAsync()).Should().Be(1);
                (await db.T3ReconcileTokens.CountAsync()).Should().Be(1);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------------
    // 6. Vision Softmax Calibration & H264FrameDecoder Dispose Safety
    // -----------------------------------------------------------------------

    [Fact]
    public void PaddleOcrOnnxEngine_DecodeCtcGreedy_UsesCalibratedSoftmaxConfidence_AndDropsNoise()
    {
        var ocr = new PaddleOcrOnnxEngine(
            TestLoggerFactory.Create<PaddleOcrOnnxEngine>(),
            charset: ["F", "0", "1", "A"]);

        // Tensor shape [1, 3 timesteps, 5 classes] (index 0=blank, 1='F', 2='0', 3='1', 4='A')
        var logits = new DenseTensor<float>(new[] { 1, 3, 5 });
        // t=0: strong logit for 'F' (index 1) -> uncalibrated raw logit 14.0f, softmax ~0.9999
        logits[0, 0, 1] = 14.0f;
        // t=1: near-uniform low confidence logits -> softmax ~0.22 < MinTokenConfidence (0.35), must be filtered out!
        logits[0, 1, 0] = 0.1f;
        logits[0, 1, 1] = 0.15f;
        logits[0, 1, 2] = 0.2f;
        logits[0, 1, 3] = 0.25f;
        logits[0, 1, 4] = 0.2f;
        // t=2: strong logit for '0' (index 2)
        logits[0, 2, 2] = 10.0f;

        var res = ocr.DecodeCtcGreedy(logits, new Rect(0, 0, 100, 32));
        res.Text.Should().Be("F0");
        res.MeanConfidence.Should().BeGreaterThan(0.9f);
        res.MeanConfidence.Should().BeLessThanOrEqualTo(1.0f);
    }

    [Fact]
    public async Task H264FrameDecoder_RapidStartAndDispose_CompletesWithoutObjectDisposedException()
    {
        for (int i = 0; i < 20; i++)
        {
            var ch = Channel.CreateUnbounded<H264NalUnit>();
            var decoder = new H264FrameDecoder(
                TestLoggerFactory.Create<H264FrameDecoder>(),
                ch,
                $"DEC-RACE-{i:00}");

            decoder.Start();
            decoder.IsStubMode.Should().Be(!H264FrameDecoder.IsFfmpegAvailable);
            await decoder.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // 7. T3 Partner Webhook Replay Headers & Health Probes
    // -----------------------------------------------------------------------

    private sealed class CapturingWebhookHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public byte[]?             LastBody    { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody    = request.Content is not null ? await request.Content.ReadAsByteArrayAsync(cancellationToken) : [];
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task OrderExportWebhook_IncludesDeliveryId_Timestamp_AndValidHmacSignature()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(conn));
        await using var sp = services.BuildServiceProvider();

        string today = VietnamTimeHelper.GetTodayDateKey();
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ShopeeOrders.Add(new ShopeeOrderEntity
            {
                OrderSn         = "261126REPLAY01",
                DeviceSerial    = "SN-R-01",
                AccountUsername = "acc_r1",
                ExitProxyIp     = "118.69.1.2",
                OrderDateKey    = today,
                Status          = ShopeeOrderStatus.ConfirmedCompleted,
                IsFinalState    = true
            });
            await db.SaveChangesAsync();
        }

        using var handler = new CapturingWebhookHandler();
        using var http    = new HttpClient(handler);
        var svc = new OrderExportAndT3Service(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: http);

        const string secret = "super-strong-t3-audit-hmac-secret-999";
        var outcome = await svc.SendDailyReportToT3Async(
            today,
            webhookUrlOverride: "https://partner-audit.example.com/t3/webhook",
            webhookSecretOverride: secret);

        outcome.Success.Should().BeTrue();
        outcome.WebhookSent.Should().BeTrue();
        handler.LastRequest.Should().NotBeNull();
        handler.LastRequest!.Headers.TryGetValues("X-BoxPhone-Delivery-Id", out var deliveryVals).Should().BeTrue();
        handler.LastRequest.Headers.TryGetValues("X-BoxPhone-Timestamp", out var tsVals).Should().BeTrue();
        handler.LastRequest.Headers.TryGetValues("X-BoxPhone-Signature-256", out var sigVals).Should().BeTrue();

        string deliveryHeader = deliveryVals!.Single();
        long.Parse(tsVals!.Single()).Should().BeGreaterThan(1_700_000_000);

        using var doc = JsonDocument.Parse(handler.LastBody!);
        doc.RootElement.GetProperty("deliveryId").GetString().Should().Be(deliveryHeader);
        doc.RootElement.TryGetProperty("sentAtUtc", out _).Should().BeTrue();

        string expectedHex = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), handler.LastBody!));
        sigVals!.Single().Should().Be($"sha256={expectedHex}");
    }

    [Fact]
    public async Task HealthProbes_And_AdminDatabaseEndpoints_ReportIntegrityAndSupportBackup()
    {
        var (conn, app) = await CreateIsolatedAppAsync();
        await using var _1 = conn;
        await using var _2 = app;

        using var anon = app.CreateClient();
        (await anon.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);

        var ready = await anon.GetAsync("/health/ready");
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
        using var readyDoc = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());
        readyDoc.RootElement.GetProperty("database").GetProperty("healthy").GetBoolean().Should().BeTrue();
        readyDoc.RootElement.GetProperty("vision").TryGetProperty("ffmpegAvailable", out _).Should().BeTrue();
        readyDoc.RootElement.GetProperty("vision").TryGetProperty("yoloStubMode", out _).Should().BeTrue();

        // /api/admin/database/* requires admin auth
        (await anon.GetAsync("/api/admin/database/integrity")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");
        var integrityResp = await admin.GetAsync("/api/admin/database/integrity");
        integrityResp.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
