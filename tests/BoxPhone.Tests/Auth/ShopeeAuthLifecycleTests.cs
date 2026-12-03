// ===========================================================================
// BoxPhone.Tests.Auth — ShopeeAuthLifecycleTests
//
// Covers OTP authentication lifecycle state machine, duplicate request/verify
// prevention, cooldown/expiration, F00/F01/429/CAPTCHA classification,
// proxy pinning during OTP entry, and Vision -> DeviceActor -> Telemetry flow.
// All tests use controlled mocks and deterministic fake clocks (NO live Shopee traffic).
// ===========================================================================
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Runtime.StateMachine;
using BoxPhone.Tests.Helpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BoxPhone.Tests.Auth;

public sealed class ShopeeAuthLifecycleTests
{
    private static ShopeeAuthSessionManager CreateManager(
        ref DateTimeOffset clock,
        Func<DateTimeOffset> clockFn,
        DeviceActorSupervisor? supervisor = null,
        HardKillSwitch? killSwitch = null,
        IUpstreamProxyFactory? proxyFactory = null,
        ITelemetryPublisher? telemetry = null)
        => new(
            TestLoggerFactory.Create<ShopeeAuthSessionManager>(),
            supervisor,
            killSwitch,
            proxyFactory,
            telemetry,
            utcNow: clockFn,
            sessionTimeout: TimeSpan.FromMinutes(15));

    [Fact]
    public async Task Auth001_StartAndFullHappyPath_RequiresExplicitVerificationBeforeAuthenticated()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
        int pinCount = 0;
        var fakeProxy = Substitute.For<IUpstreamProxy>();
        fakeProxy.PinForCriticalWorkflow().Returns(_ =>
        {
            Interlocked.Increment(ref pinCount);
            return new CallbackLease(() => Interlocked.Decrement(ref pinCount));
        });
        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create("AUTH-DEV-01").Returns(fakeProxy);

        var telemetryEvents = new ConcurrentQueue<(string Event, object? Payload)>();
        var telemetry = Substitute.For<ITelemetryPublisher>();
        telemetry.PublishAsync(Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                telemetryEvents.Enqueue((ci.Arg<string>(), ci.Arg<object?>()));
                return Task.CompletedTask;
            });

        using var mgr = CreateManager(ref now, () => now, proxyFactory: proxyFactory, telemetry: telemetry);

        // 1. Start session with valid VN phone -> masked safely, proxy pinned
        var start = await mgr.StartSessionAsync("AUTH-DEV-01", "0987654321", "VN");
        start.Success.Should().BeTrue();
        start.Snapshot!.State.Should().Be(ShopeeAuthSessionState.AuthenticationPending);
        start.Snapshot.MaskedAccountHint.Should().Be("098****321");
        start.Snapshot.MaskedAccountHint.Should().NotContain("987654");
        start.Snapshot.ProxyPinned.Should().BeTrue();
        Volatile.Read(ref pinCount).Should().Be(1);
        mgr.IsAuthSessionActive("AUTH-DEV-01").Should().BeTrue();
        mgr.IsAutomationBlocked("AUTH-DEV-01").Should().BeTrue();
        mgr.CheckPostLoginReady("AUTH-DEV-01").Ready.Should().BeFalse();

        // 2. OTP request -> OtpRequesting -> OtpSent
        string corrId = start.Snapshot.CorrelationId;
        var req = await mgr.BeginOtpRequestAsync("AUTH-DEV-01", corrId);
        req.Success.Should().BeTrue();
        req.Snapshot!.State.Should().Be(ShopeeAuthSessionState.OtpRequesting);
        req.Snapshot.OtpRequestCount.Should().Be(1);

        var sent = await mgr.MarkOtpSentAsync("AUTH-DEV-01", otpTtlSeconds: 180, resendCooldownSeconds: 60, corrId);
        sent.Success.Should().BeTrue();
        sent.Snapshot!.State.Should().Be(ShopeeAuthSessionState.OtpSent);
        sent.Snapshot.OtpExpiresUtc.Should().Be(now.AddSeconds(180));

        // 3. Begin OTP verification MUST NOT prematurely mark Authenticated
        var verify = await mgr.BeginOtpVerificationAsync("AUTH-DEV-01", otpLength: 6, corrId);
        verify.Success.Should().BeTrue();
        verify.Snapshot!.State.Should().Be(ShopeeAuthSessionState.OtpVerifying);
        mgr.CheckPostLoginReady("AUTH-DEV-01").Ready.Should().BeFalse();

        // 4. Complete authentication -> Authenticated, pin released, post-login gate opens
        var complete = await mgr.CompleteAuthenticationAsync("AUTH-DEV-01", corrId);
        complete.Success.Should().BeTrue();
        complete.Snapshot!.State.Should().Be(ShopeeAuthSessionState.Authenticated);
        complete.Snapshot.AutomationBlocked.Should().BeFalse();
        complete.Snapshot.ProxyPinned.Should().BeFalse();
        Volatile.Read(ref pinCount).Should().Be(0);
        mgr.IsAuthSessionActive("AUTH-DEV-01").Should().BeFalse();
        mgr.CheckPostLoginReady("AUTH-DEV-01").Ready.Should().BeTrue();
        telemetryEvents.Should().Contain(e => e.Event == TelemetryEvents.OnAuthSessionUpdated);
    }

    [Theory]
    [InlineData("AUTH-BAD", "0123", "VN")]          // Invalid VN phone
    [InlineData("AUTH-BAD", "", "VN")]              // Empty account
    [InlineData("AUTH-BAD", "0987654321", "XX")]    // Unsupported market
    [InlineData("../bad", "0987654321", "VN")]      // Path traversal serial
    [InlineData("DEV;id", "0987654321", "VN")]      // Shell injection serial
    public async Task Auth002_InvalidInputs_AreRejectedBeforeStateTransition(
        string serial, string account, string market)
    {
        var now = DateTimeOffset.UtcNow;
        using var mgr = CreateManager(ref now, () => now);

        var res = await mgr.StartSessionAsync(serial, account, market);
        res.Success.Should().BeFalse();
        res.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task Auth003_DuplicateRequests_ResendCooldown_And_OtpRequestLimit_AreEnforced()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
        using var mgr = CreateManager(ref now, () => now);

        var s1 = await mgr.StartSessionAsync("AUTH-DUP-01", "shop_acc_01", "VN");
        string corr = s1.Snapshot!.CorrelationId;

        // Duplicate start rejected with 409
        var dupStart = await mgr.StartSessionAsync("AUTH-DUP-01", "shop_acc_01", "VN");
        dupStart.Success.Should().BeFalse();
        dupStart.StatusCode.Should().Be(409);

        // OTP request #1
        (await mgr.BeginOtpRequestAsync("AUTH-DUP-01", corr)).Success.Should().BeTrue();
        // Duplicate while still OtpRequesting rejected with 409
        var dupReq = await mgr.BeginOtpRequestAsync("AUTH-DUP-01", corr);
        dupReq.Success.Should().BeFalse();
        dupReq.StatusCode.Should().Be(409);
        dupReq.ErrorCode.Should().Be("DUPLICATE_OTP_REQUEST");

        (await mgr.MarkOtpSentAsync("AUTH-DUP-01", 180, 60, corr)).Success.Should().BeTrue();

        // Resend before 60s cooldown rejected with 429
        now = now.AddSeconds(20);
        var tooEarly = await mgr.BeginOtpRequestAsync("AUTH-DUP-01", corr);
        tooEarly.Success.Should().BeFalse();
        tooEarly.StatusCode.Should().Be(429);
        tooEarly.ErrorCode.Should().Be("OTP_RESEND_COOLDOWN");

        // After 60s -> #2 and #3 succeed; #4 blocked by MaxOtpRequests=3
        now = now.AddSeconds(41);
        (await mgr.BeginOtpRequestAsync("AUTH-DUP-01", corr)).Success.Should().BeTrue();
        (await mgr.MarkOtpSentAsync("AUTH-DUP-01", 180, 60, corr)).Success.Should().BeTrue();

        now = now.AddSeconds(61);
        (await mgr.BeginOtpRequestAsync("AUTH-DUP-01", corr)).Success.Should().BeTrue();
        (await mgr.MarkOtpSentAsync("AUTH-DUP-01", 180, 60, corr)).Success.Should().BeTrue();

        now = now.AddSeconds(61);
        var overCap = await mgr.BeginOtpRequestAsync("AUTH-DUP-01", corr);
        overCap.Success.Should().BeFalse();
        overCap.StatusCode.Should().Be(429);
        overCap.ErrorCode.Should().Be("OTP_REQUEST_LIMIT_EXCEEDED");
    }

    [Fact]
    public async Task Auth004_ExpiredOtp_TransitionsToOtpExpired_And_CannotCompleteAuthentication()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
        using var mgr = CreateManager(ref now, () => now);

        var s = await mgr.StartSessionAsync("AUTH-EXP-01", "0987654321", "VN");
        string corr = s.Snapshot!.CorrelationId;
        await mgr.BeginOtpRequestAsync("AUTH-EXP-01", corr);
        await mgr.MarkOtpSentAsync("AUTH-EXP-01", otpTtlSeconds: 180, resendCooldownSeconds: 60, corr);

        // Advance clock past 180s TTL
        now = now.AddSeconds(181);
        var verify = await mgr.BeginOtpVerificationAsync("AUTH-EXP-01", otpLength: 6, corr);
        verify.Success.Should().BeFalse();
        verify.ErrorCode.Should().Be("OTP_EXPIRED");
        verify.Snapshot!.State.Should().Be(ShopeeAuthSessionState.OtpExpired);

        // Must refuse CompleteAuthenticationAsync from OtpExpired
        var complete = await mgr.CompleteAuthenticationAsync("AUTH-EXP-01", corr);
        complete.Success.Should().BeFalse();
        complete.StatusCode.Should().Be(409);
    }

    [Theory]
    [InlineData("F00", null, ShopeeAuthSessionState.Failed, ShopeeErrorSource.ProviderDecision, "PROVIDER_ERROR_F00_UNVERIFIED_TRIGGER")]
    [InlineData("F01", null, ShopeeAuthSessionState.Failed, ShopeeErrorSource.ProviderDecision, "PROVIDER_ERROR_F01_UNVERIFIED_TRIGGER")]
    [InlineData("F02", null, ShopeeAuthSessionState.Failed, ShopeeErrorSource.ProviderDecision, "PROVIDER_ERROR_F02_UNVERIFIED_TRIGGER")]
    [InlineData("CAPTCHA_SLIDER", null, ShopeeAuthSessionState.VerificationRequired, ShopeeErrorSource.ProviderDecision, "VERIFICATION_OR_CAPTCHA_REQUIRED")]
    [InlineData("HTTP_429", 429, ShopeeAuthSessionState.RateLimited, ShopeeErrorSource.ProviderDecision, "RATE_LIMITED_429")]
    [InlineData("ACCOUNT_RESTRICTED", 403, ShopeeAuthSessionState.AccountRestricted, ShopeeErrorSource.ProviderDecision, "ACCOUNT_RESTRICTED_OR_BLOCKED")]
    [InlineData("SESSION_EXPIRED", 401, ShopeeAuthSessionState.SessionExpired, ShopeeErrorSource.SessionState, "SESSION_EXPIRED_OR_UNAUTHORIZED_401")]
    [InlineData("NETWORK_TIMEOUT", 408, ShopeeAuthSessionState.Failed, ShopeeErrorSource.Network, "NETWORK_TIMEOUT_OUTCOME_UNKNOWN")]
    public async Task Auth005_ProviderAndSecurityErrors_PreserveRawCode_TripActorBreaker_And_BlockRetry(
        string rawCode,
        int? httpCode,
        ShopeeAuthSessionState expectedState,
        ShopeeErrorSource expectedSource,
        string expectedClass)
    {
        var now = DateTimeOffset.UtcNow;
        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var sup = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        const string serial = "AUTH-ERR-01";
        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        actor.MarkBootstrapped();
        actor.Start();
        sup.Register(actor);

        using var mgr = CreateManager(ref now, () => now, supervisor: sup, killSwitch: ks);
        var start = await mgr.StartSessionAsync(serial, "user_err_test", "VN");
        await mgr.BeginOtpRequestAsync(serial, start.Snapshot!.CorrelationId);

        var outcome = await mgr.RecordProviderOutcomeAsync(
            serial, rawCode, httpCode, message: null, retryAfterSeconds: 90, start.Snapshot.CorrelationId);

        outcome.Success.Should().BeTrue();
        outcome.Snapshot!.State.Should().Be(expectedState);
        outcome.Snapshot.LastErrorCode.Should().Be(rawCode);
        outcome.Snapshot.LastErrorSource.Should().Be(expectedSource);
        outcome.Snapshot.LastError!.Classification.Should().Be(expectedClass);
        outcome.Snapshot.LastError.IsRetryable.Should().BeFalse();
        outcome.Snapshot.AutomationBlocked.Should().BeTrue();
        actor.IsCircuitBreakerOpen.Should().BeTrue("provider error/CAPTCHA/timeout must open device circuit breaker");
    }

    [Fact]
    public async Task Auth006_ProxyAutoRotationCron_DefersRotationDuringActiveOtpSession_AndBackoffsLockedHeal()
    {
        const string serial = "AUTH-CRON-01";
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
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id                = "p-auth-cron",
                Name              = "Rotate1m",
                Type              = "ExternalSocks5",
                Host              = "127.0.0.1",
                Port              = 10801,
                RotationUrl       = "http://127.0.0.1/rot",
                AutoRotateMinutes = 1,
                LastRotatedUtc    = DateTimeOffset.UtcNow.AddMinutes(-10),
                CreatedUtc        = DateTimeOffset.UtcNow.AddMinutes(-20)
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial          = serial,
                AssignedProxyId = "p-auth-cron",
                TargetPackage   = "com.shopee.vn",
                NetworkMode     = "pc-proxy",
                LastSeenUtc     = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            await db.SaveChangesAsync();
        }

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        ks.EnsureDeviceRegistered(serial);
        ks.Release(serial); // Active network for login

        await using var sup = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        int rotateCalls = 0;
        var proxy = Substitute.For<IUpstreamProxy>();
        proxy.IsPinned.Returns(false);
        proxy.RotateIpAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref rotateCalls);
            return ValueTask.FromResult(new IpRotationResult(false, "", "", "", "", false, 0, "", "Should stay deferred"));
        });
        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(serial).Returns(proxy);

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            proxy,
            ks);
        actor.MarkBootstrapped();
        actor.Start();
        sup.Register(actor);

        var coord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks,
            sup,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            shellExecutorOverride: (_, _, _) => ValueTask.FromResult(string.Empty),
            tunnelBootstrapperOverride: (_, _) => ValueTask.FromResult(true),
            proxyFactoryOverride: proxyFactory,
            pcWanIpOverride: _ => Task.FromResult("14.161.1.1"));

        var now = DateTimeOffset.UtcNow;
        using var authMgr = CreateManager(ref now, () => now, supervisor: sup, killSwitch: ks, proxyFactory: proxyFactory);
        await authMgr.StartSessionAsync(serial, "0987654321", "VN");

        var cron = new ProxyAutoRotationService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            coord,
            sup,
            TestLoggerFactory.Create<ProxyAutoRotationService>(),
            ks,
            authMgr);

        // Even though AutoRotateMinutes=1 and LastRotatedUtc is 10m ago, cron MUST defer while OTP session active!
        await cron.TickRotationCronAsync(CancellationToken.None);
        Volatile.Read(ref rotateCalls).Should().Be(0,
            because: "auto-rotation MUST NOT kill Shopee or rotate IP mid-OTP");
    }

    [Fact]
    public async Task Auth007_VisionErrorCodeF00_FromIdleActor_TransitionsToCaptchaDetected_AndResetsCleanly()
    {
        const string serial = "AUTH-VIS-01";
        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        var alerts = new ConcurrentQueue<DeviceAlert>();

        var vision = Substitute.For<IVisionEngine>();
        vision.DetectErrorCode(Arg.Any<H264NalUnit>()).Returns(AppErrorCode.F00);

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor(serial, "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks,
            auditor: null,
            visionEngine: vision);

        actor.OnAlert += a => { alerts.Enqueue(a); return ValueTask.CompletedTask; };
        actor.MarkBootstrapped();
        actor.Start();

        actor.State.Should().Be(DeviceLifecycleState.Idle);

        var frame = new H264NalUnit(new byte[] { 1, 2, 3 }, 1, true, 1080, 2220);
        var detected = await actor.EvaluateFrameWithVisionAsync(frame);

        detected.Should().Be(AppErrorCode.F00);
        actor.State.Should().Be(DeviceLifecycleState.CaptchaDetected);
        actor.IsCircuitBreakerOpen.Should().BeTrue();
        alerts.Should().Contain(a => a.Type == AlertType.ErrorCodeFound && a.Detail == "F00");

        // Operator reset moves actor back to Idle and closes CB
        await actor.PostAsync(new ActorMessage.ResetCircuitBreaker());
        for (int i = 0; i < 40 && actor.State != DeviceLifecycleState.Idle; i++)
            await Task.Delay(25);

        actor.State.Should().Be(DeviceLifecycleState.Idle);
        actor.IsCircuitBreakerOpen.Should().BeFalse();
    }

    [Fact]
    public async Task Auth008_AuthSessionHttpEndpoints_E2E_HappyPath_And_WorkflowBlockDuringOtp()
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        await using var baseFactory = new WebApplicationFactory<Program>();
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                s.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
            }));

        using (var init = factory.Services.CreateScope())
        {
            var db = init.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        // 1. Start OTP session via API
        var startResp = await client.PostAsJsonAsync("/api/devices/E2E-AUTH-01/auth-session/start", new
        {
            accountHint = "0987654321",
            market      = "VN"
        });
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var startDoc = JsonDocument.Parse(await startResp.Content.ReadAsStringAsync());
        string corrId = startDoc.RootElement.GetProperty("snapshot").GetProperty("correlationId").GetString()!;

        // 2. Starting an automated workflow while OTP is pending MUST be blocked with 409 Conflict
        var wfBlocked = await client.PostAsJsonAsync("/api/devices/E2E-AUTH-01/workflow/start", new
        {
            workflowId   = "wf-1",
            workflowJson = "{}"
        });
        wfBlocked.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 3. Complete full OTP transitions via REST endpoints
        (await client.PostAsJsonAsync("/api/devices/E2E-AUTH-01/auth-session/otp-request", new { correlationId = corrId }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/devices/E2E-AUTH-01/auth-session/otp-sent", new { correlationId = corrId }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/devices/E2E-AUTH-01/auth-session/otp-verify", new { otpLength = 6, correlationId = corrId }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/devices/E2E-AUTH-01/auth-session/complete", new { correlationId = corrId }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var gateResp = await client.GetAsync("/api/devices/E2E-AUTH-01/auth-session/post-login-ready");
        gateResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var gateDoc = JsonDocument.Parse(await gateResp.Content.ReadAsStringAsync());
        gateDoc.RootElement.GetProperty("ready").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Auth009_RegisteredLockedKillSwitch_BlocksStartAndPostLoginGate()
    {
        const string serial = "AUTH-KS-LOCK-01";
        var now = DateTimeOffset.UtcNow;
        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        ks.EnsureDeviceRegistered(serial); // Active (fail-closed)

        using var mgr = CreateManager(ref now, () => now, killSwitch: ks);
        var lockedStart = await mgr.StartSessionAsync(serial, "0987654321", "VN");
        lockedStart.Success.Should().BeFalse();
        lockedStart.StatusCode.Should().Be(409);
        lockedStart.ErrorCode.Should().Be("KILL_SWITCH_ACTIVE");

        ks.Release(serial);
        var unlockedStart = await mgr.StartSessionAsync(serial, "0987654321", "VN");
        unlockedStart.Success.Should().BeTrue();

        // Engaging KillSwitch mid-session closes post-login readiness gate immediately
        ks.Engage(serial, KillReason.ManualOverride);
        mgr.CheckPostLoginReady(serial).Ready.Should().BeFalse();
    }

    private sealed class CallbackLease(Action onDispose) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) onDispose(); }
    }
}
