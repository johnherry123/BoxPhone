using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Tests.Server;

public sealed class Batch7ApiAndUiTests
{
    [Fact]
    public async Task SmartSetup_ParsesIpv6AndAtPassword_RejectsBadPorts_AndMasksPasswords()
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
            // Two ShopeeAccounts pointing to the same device serial must NOT break GET /api/devices/profiles
            db.Devices.Add(new DeviceEntity { Serial = "B7-DEV-1", NetworkMode = "pc-proxy" });
            db.ShopeeAccounts.AddRange(
                new ShopeeAccountEntity { AssignedDeviceSerial = "B7-DEV-1", Username = "old_acc", UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(-5) },
                new ShopeeAccountEntity { AssignedDeviceSerial = "B7-DEV-1", Username = "new_acc", UpdatedUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "dev-api-key-local");

        // GET /api/devices/profiles succeeds even with duplicate AssignedDeviceSerial
        var profResp = await client.GetAsync("/api/devices/profiles");
        profResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Smart-setup: 2 valid (at-password + IPv6) + 1 duplicate + 2 invalid ports
        var setupResp = await client.PostAsJsonAsync("/api/proxies/smart-setup", new
        {
            rawList = "10.0.0.1:1080:usr1:p@ssword\n[2001:db8::1]:8080:usr2:sec2\n10.0.0.1:1080:usr1:p@ssword\n10.0.0.2:70000\n10.0.0.3:0",
            protocol = "socks5"
        });
        setupResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await setupResp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("imported").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("rejectedCount").GetInt32().Should().Be(2);

        // GET /api/proxies must NOT return plaintext password
        var listResp = await client.GetAsync("/api/proxies");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string rawListJson = await listResp.Content.ReadAsStringAsync();
        rawListJson.Should().Contain("\"hasPassword\":true");
        rawListJson.Should().NotContain("p@ssword");
        rawListJson.Should().NotContain("sec2");

        // Reject invalid port via POST /api/proxies
        var badPortResp = await client.PostAsJsonAsync("/api/proxies", new
        {
            name = "bad", type = "ExternalSocks5", host = "10.0.0.9", port = 99999
        });
        badPortResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Reject traversal/invalid packages in template API
        var badTplResp = await client.PostAsJsonAsync("/api/session-reset/templates", new
        {
            name = "bad-tpl", targetPackagesCsv = "../etc;rm -rf /"
        });
        badTplResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void Config_Frontend_And_StealthScript_SecurityInvariantsHold()
    {
        string repoRoot = FindRepoRoot();

        string appSettings = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/appsettings.json"));
        appSettings.Should().Contain("\"KeepUnderlyingNetwork\": false");

        string playerJs = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/wwwroot/js/h264-player.js"));
        playerJs.Should().Contain("_fallbackGen");
        playerJs.Should().Contain("_forceFallback");
        playerJs.Should().Contain("_decodeSubmitted");
        playerJs.Should().Contain("visibilitychange");
        playerJs.Should().Contain("0x28");
        playerJs.Should().Contain("avc1.42E028");
        playerJs.Should().NotContain("access_token=");

        string controlJs = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/wwwroot/js/control-center.js"));
        controlJs.Should().Contain("PASTE_QUEUES");
        controlJs.Should().Contain("prevFocus");
        controlJs.Should().Contain("resolveImeCodeChar");
        controlJs.Should().Contain("NumpadEnter");
        controlJs.Should().NotContain("return STATE.token;");

        string tunnelBridge = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Networking/Tunnel/ProxyTunnelBridge.cs"));
        tunnelBridge.Should().Contain("https://1.1.1.1/dns-query");

        string scrcpyMgr = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Android/Scrcpy/ScrcpyServerManager.cs"));
        scrcpyMgr.Should().Contain("CreateUhidKeyboardAsync");
        scrcpyMgr.Should().Contain("i-frame-interval=0");

        foreach (string htmlName in new[] { "index.html", "watch.html", "reconcile.html" })
        {
            string html = File.ReadAllText(Path.Combine(repoRoot, "src/BoxPhone.Server/wwwroot", htmlName));
            html.Should().Contain("no-referrer");
            html.Should().NotContain("fonts.googleapis.com");
        }

        string ps1 = File.ReadAllText(Path.Combine(repoRoot, "tools/Verify-StealthDevice.ps1"));
        ps1.Should().NotContain("pgrep -af 'adb shell input'");
        ps1.Should().Contain("Fail \"C6: Direct PC leak\"");
        ps1.Should().Contain("com\\.android\\.commands\\.input");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BoxPhone.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate BoxPhone.slnx");
    }
}
