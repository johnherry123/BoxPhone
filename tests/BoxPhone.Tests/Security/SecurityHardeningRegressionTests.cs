// ===========================================================================
// BoxPhone.Tests.Security — SecurityHardeningRegressionTests
//
// Verifies security & reliability remediations across the entire codebase:
//   • DPAPI proxy credential protection at rest & response masking
//   • SSRF protection on T3 webhooks, Telegram tokens, proxy reset URLs, open-url
//   • APK upload validation & serial injection blocking
//   • ExternalSocks5Proxy / ExternalHttpProxy secret URL redaction & 401/429 handling
//   • ScrcpyControlSocket SendTextSmartAsync concurrency serialization
//   • Frontend credential-free login & double-submit action locking
// ===========================================================================
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.Upstream;
using BoxPhone.Tests.Helpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BoxPhone.Tests.Security;

public sealed class SecurityHardeningRegressionTests
{
    [Fact]
    public void ProxySecretProtector_RoundTripsOnWindows_IsIdempotent_AndReadsLegacyPlaintext()
    {
        const string secret = "p@ss!word#2026";
        string? protectedVal = ProxySecretProtector.Protect(secret);

        if (OperatingSystem.IsWindows())
        {
            protectedVal.Should().StartWith(ProxySecretProtector.DpapiPrefix);
            protectedVal.Should().NotContain(secret);
            ProxySecretProtector.Protect(protectedVal).Should().Be(protectedVal);
        }

        ProxySecretProtector.Unprotect(protectedVal).Should().Be(secret);
        ProxySecretProtector.Unprotect("legacy-plaintext-pw").Should().Be("legacy-plaintext-pw");
        ProxySecretProtector.Unprotect(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://127.0.0.1/hook", OutboundUrlPolicy.ExternalWebhook, false)]
    [InlineData("http://localhost:8080/hook", OutboundUrlPolicy.ExternalWebhook, false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", OutboundUrlPolicy.ExternalWebhook, false)]
    [InlineData("http://10.0.0.5/internal", OutboundUrlPolicy.ExternalWebhook, false)]
    [InlineData("http://user:pass@example.com/hook", OutboundUrlPolicy.ExternalWebhook, false)]
    [InlineData("file:///etc/passwd", OutboundUrlPolicy.ExternalWebhook, false)]
    [InlineData("https://partner.example.com/hook", OutboundUrlPolicy.ExternalWebhook, true)]
    [InlineData("http://127.0.0.1/rotate", OutboundUrlPolicy.ProxyResetLink, true)]
    [InlineData("http://169.254.169.254/latest/meta-data/", OutboundUrlPolicy.ProxyResetLink, false)]
    [InlineData("file:///C:/secret.txt", OutboundUrlPolicy.DeviceBrowserUrl, false)]
    [InlineData("https://shopee.vn", OutboundUrlPolicy.DeviceBrowserUrl, true)]
    public void SecurityValidation_OutboundUrlPolicies_EnforceSsrfGuards(
        string url, OutboundUrlPolicy policy, bool expectedValid)
    {
        bool actual = SecurityValidation.ValidateOutboundHttpUrl(url, policy, out _, out _);
        actual.Should().Be(expectedValid);
    }

    [Fact]
    public void SecurityValidation_RedactUrlSecrets_And_TelegramAndApkChecks()
    {
        SecurityValidation.RedactUrlSecrets("https://proxy.example.com/reset?api_key=TOPSECRET123")
            .Should().Be("https://proxy.example.com/reset?[REDACTED]");

        SecurityValidation.IsValidTelegramBotToken("123456789:AAF_abcdefghijklmnopqrstuvwxyz123")
            .Should().BeTrue();
        SecurityValidation.IsValidTelegramBotToken("../../evil/path?x=1")
            .Should().BeFalse();

        SecurityValidation.IsValidDeviceSerial("R3CT90ABCD").Should().BeTrue();
        SecurityValidation.IsValidDeviceSerial("192.168.1.50:5555").Should().BeTrue();
        SecurityValidation.IsValidDeviceSerial("../escape").Should().BeFalse();
        SecurityValidation.IsValidDeviceSerial("DEV;rm -rf /").Should().BeFalse();

        SecurityValidation.IsValidApkUpload("base.apk", [0x50, 0x4B, 0x03, 0x04], 1024, out _).Should().BeTrue();
        SecurityValidation.IsValidApkUpload("payload.exe", [0x4D, 0x5A, 0x90, 0x00], 1024, out _).Should().BeFalse();
        SecurityValidation.IsValidApkUpload("fake.apk", [0x00, 0x00, 0x00, 0x00], 1024, out _).Should().BeFalse();
    }

    [Fact]
    public async Task OrderExportAndT3Service_BlocksSsrfWebhookAndBadTelegramToken_WithoutSendingHttp()
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(sqlite));
        await using var sp = services.BuildServiceProvider();

        using (var init = sp.CreateScope())
            await init.ServiceProvider.GetRequiredService<BoxPhoneDbContext>().Database.EnsureCreatedAsync();

        int httpCalls = 0;
        var countingHttp = new HttpClient(new CountingHandler(() => Interlocked.Increment(ref httpCalls)));
        var svc = new OrderExportAndT3Service(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TestLoggerFactory.Create<OrderExportAndT3Service>(),
            http: countingHttp);

        var outcome = await svc.SendDailyReportToT3Async(
            dateKey: "2026-12-03",
            telegramTokenOverride: "../../../etc",
            telegramChatOverride: "12345",
            webhookUrlOverride: "http://169.254.169.254/latest/meta-data",
            webhookSecretOverride: "strong-nonplaceholder-secret-2026");

        outcome.Success.Should().BeFalse();
        outcome.TelegramSent.Should().BeFalse();
        outcome.WebhookSent.Should().BeFalse();
        Volatile.Read(ref httpCalls).Should().Be(0, because: "unsafe Telegram token and SSRF webhook must be blocked pre-flight");
    }

    [Fact]
    public async Task ProxyAndDeviceEndpoints_EncryptPasswords_MaskResponses_AndRejectInjectionInputs()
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
            await init.ServiceProvider.GetRequiredService<BoxPhoneDbContext>().Database.EnsureCreatedAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        // 1. POST /api/proxies masks password in response & encrypts at rest (on Windows)
        var createResp = await client.PostAsJsonAsync("/api/proxies", new
        {
            name         = "VN Proxy",
            type         = "ExternalSocks5",
            host         = "10.0.0.5",
            port         = 1080,
            username     = "usr1",
            password     = "SuperSecretPass!",
            rotationUrl  = "https://proxy.example.com/rotate"
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        string createdJson = await createResp.Content.ReadAsStringAsync();
        createdJson.Should().NotContain("SuperSecretPass!");
        createdJson.Should().Contain("\"hasPassword\":true");

        using var doc = JsonDocument.Parse(createdJson);
        string proxyId = doc.RootElement.GetProperty("id").GetString()!;

        using (var verify = factory.Services.CreateScope())
        {
            var db = verify.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var row = await db.ProxyProfiles.FindAsync(proxyId);
            row.Should().NotBeNull();
            if (OperatingSystem.IsWindows())
            {
                row!.Password.Should().StartWith(ProxySecretProtector.DpapiPrefix);
                ProxySecretProtector.Unprotect(row.Password).Should().Be("SuperSecretPass!");
            }
        }

        // 2. Reject SSRF metadata reset URL on POST /api/proxies
        var badReset = await client.PostAsJsonAsync("/api/proxies", new
        {
            name        = "Bad",
            type        = "ExternalSocks5",
            host        = "10.0.0.8",
            port        = 1080,
            rotationUrl = "http://169.254.169.254/latest/meta-data"
        });
        badReset.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 3. Reject dangerous schemes & traversal serials on DeviceEndpoints
        (await client.PostAsJsonAsync("/api/devices/VALID-01/open-url", new { url = "javascript:alert(1)" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/devices/VALID-01/open-url", new { url = "intent://scan/#Intent;end" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/devices/bad;id/wake", new { }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 4. Reject invalid non-APK upload on install-apk
        using var mp = new MultipartFormDataContent();
        var bogusContent = new ByteArrayContent([0x00, 0x01, 0x02, 0x03, 0x04]);
        bogusContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        mp.Add(bogusContent, "file", "bad.txt");
        (await client.PostAsync("/api/devices/VALID-01/install-apk", mp))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ExternalProxies_RedactResetUrlLogs_AndStopRetryingOn401Or429()
    {
        int hits = 0;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var s = await listener.AcceptSocketAsync(cts.Token);
                    Interlocked.Increment(ref hits);
                    await using var st = new NetworkStream(s, ownsSocket: false);
                    byte[] buf = new byte[1024];
                    _ = await st.ReadAsync(buf, cts.Token);
                    byte[] resp = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 401 Unauthorized\r\nContent-Length: 12\r\nConnection: close\r\n\r\nBad API key!");
                    await st.WriteAsync(resp, cts.Token);
                }
                catch { break; }
            }
        });

        var capturedLogs = new ConcurrentQueue<string>();
        var logger = new CaptureLogger<ExternalSocks5Proxy>(capturedLogs);
        var opts = new ExternalSocks5Options(
            "127.0.0.1", 1080, "", "",
            $"http://127.0.0.1:{port}/rotate?api_key=MY_SECRET_TOKEN_XYZ",
            RotationWaitMs: 100, MaxRotationRetries: 4, RotationStabilizationMs: 100);

        await using var socks5 = new ExternalSocks5Proxy(logger, opts);
        var res = await socks5.RotateIpAsync(cts.Token);

        res.Success.Should().BeFalse();
        Volatile.Read(ref hits).Should().Be(1, because: "HTTP 401 must fail fast without retrying or polling");
        string allLogs = string.Join("\n", capturedLogs);
        allLogs.Should().NotContain("MY_SECRET_TOKEN_XYZ");
        allLogs.Should().Contain("?[REDACTED]");
    }

    [Fact]
    public async Task ScrcpyControlSocket_SendTextSmartAsync_SerializesConcurrentOtpWrites()
    {
        var capturedReports = new ConcurrentQueue<byte[]>();
        await using var sink = new UhidCaptureStream(capturedReports);
        using var ctrl = new ScrcpyControlSocket(null, sink, TestLoggerFactory.Create<ScrcpyControlSocket>(), "SCRCPY-SEQ");

        var t1 = ctrl.SendTextSmartAsync("1111").AsTask();
        var t2 = ctrl.SendTextSmartAsync("2222").AsTask();
        await Task.WhenAll(t1, t2);

        // Extract non-zero key press reports (MsgUhidInput=13 bytes total, HID usage byte at index 7 != 0)
        var pressBytes = capturedReports
            .Where(f => f.Length == 13 && f[0] == BoxPhone.Android.Adb.AdbConstants.MsgUhidInput && f[7] != 0)
            .Select(f => f[7])
            .ToList();

        pressBytes.Should().HaveCount(8);
        byte firstKey = pressBytes[0];
        // First 4 keypresses must all equal firstKey, last 4 must all equal the other key — ZERO interleaving!
        pressBytes.Take(4).Should().OnlyContain(b => b == firstKey);
        byte secondKey = pressBytes[4];
        secondKey.Should().NotBe(firstKey);
        pressBytes.Skip(4).Should().OnlyContain(b => b == secondKey);
    }

    [Fact]
    public void FrontendAssets_HaveNoHardcodedDevSecrets_AndContainDoubleSubmitAndQueueGuards()
    {
        string repoRoot = FindRepoRoot();
        string indexHtml     = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/wwwroot/index.html"));
        string controlJs     = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/wwwroot/js/control-center.js"));
        string reconcileHtml = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/wwwroot/reconcile.html"));

        indexHtml.Should().NotContain("dev-api-key-local");
        controlJs.Should().NotContain("dev-api-key-local");
        controlJs.Should().Contain("withActionLock");
        controlJs.Should().Contain("KEY_QUEUES");
        controlJs.Should().Contain("OnAuthSessionUpdated");
        reconcileHtml.Should().Contain("inflightFeedback");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BoxPhone.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate BoxPhone.slnx");
    }

    private sealed class CountingHandler(Action onCall) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onCall();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class CaptureLogger<T>(ConcurrentQueue<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => lines.Enqueue(formatter(state, exception));
    }

    private sealed class UhidCaptureStream(ConcurrentQueue<byte[]> frames) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count)
            => frames.Enqueue(buffer.AsSpan(offset, count).ToArray());
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            frames.Enqueue(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            frames.Enqueue(buffer.AsSpan(offset, count).ToArray());
            return Task.CompletedTask;
        }
    }
}
