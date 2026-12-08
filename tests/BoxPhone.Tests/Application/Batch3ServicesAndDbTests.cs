using System.Reflection;
using BoxPhone.Android.Bootstrapping;
using BoxPhone.Application.Services;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.Actors;
using BoxPhone.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BoxPhone.Tests.Application;

public sealed class Batch3ServicesAndDbTests
{
    [Fact]
    public async Task BoxPhoneDbContext_UtcDateTimeOffsetConverter_OrdersAndFiltersAccuratelyInSql()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<BoxPhoneDbContext>().UseSqlite(conn).Options;
        await using var db = new BoxPhoneDbContext(opts);
        await db.Database.EnsureCreatedAsync();

        // Same instant & staggered instants expressed in different offsets (+07:00, -05:00, +00:00)
        var tOld = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(7));  // 05:00 UTC
        var tMid = new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.FromHours(-5));  // 06:00 UTC
        var tNew = new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero);           // 07:00 UTC

        db.IpHistory.AddRange(
            new IpHistoryEntity { DeviceSerial = "S1", Ip = "1.1.1.1", TimestampUtc = tNew },
            new IpHistoryEntity { DeviceSerial = "S1", Ip = "1.1.1.2", TimestampUtc = tOld },
            new IpHistoryEntity { DeviceSerial = "S1", Ip = "1.1.1.3", TimestampUtc = tMid });
        await db.SaveChangesAsync();

        var ordered = await db.IpHistory
            .Where(h => h.DeviceSerial == "S1" && h.TimestampUtc > tOld)
            .OrderBy(h => h.TimestampUtc)
            .ToListAsync();

        ordered.Select(x => x.Ip).Should().Equal("1.1.1.3", "1.1.1.1");
    }

    [Fact]
    public async Task DatabaseInitializer_PreservesOperatorTemplateToggle_AndCreatesIpHistoryIndex()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(conn));
        await using var sp = services.BuildServiceProvider();

        const string tplA = "tpl-default";
        const string tplB = "tpl-reinstall";
        DatabaseInitializer.Initialize(sp, tplA, tplB);

        using (var modScope = sp.CreateScope())
        {
            var db = modScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var tpl = (await db.ApprovedProfileTemplates.FindAsync(tplA))!;
            tpl.ForceReinstallApks.Should().BeFalse(because: "default reset template must preserve natural APK install metadata");
            tpl.ForceReinstallApks = true;
            await db.SaveChangesAsync();
        }

        // Re-run initializer (simulates restart)
        DatabaseInitializer.Initialize(sp, tplA, tplB);

        using (var checkScope = sp.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var tpl = (await db.ApprovedProfileTemplates.FindAsync(tplA))!;
            tpl.ForceReinstallApks.Should().BeTrue(because: "operator edit must survive restart");

            using var cmd = db.Database.GetDbConnection().CreateCommand();
            if (cmd.Connection!.State != System.Data.ConnectionState.Open) cmd.Connection.Open();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name='IX_IpHistory_DeviceSerial_TimestampUtc';";
            var idx = cmd.ExecuteScalar() as string;
            idx.Should().Be("IX_IpHistory_DeviceSerial_TimestampUtc");
        }
    }

    [Fact]
    public async Task ProxyAutoRotationService_SkipsNonOperationalStates()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BoxPhoneDbContext>(o => o.UseSqlite(conn));
        await using var sp = services.BuildServiceProvider();

        using (var seed = sp.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Id = "dcom-1", Name = "Dcom", Type = "DcomHiLink",
                LocalNicIp = "192.168.8.100", AutoRotateMinutes = 1,
                LastRotatedUtc = DateTimeOffset.UtcNow.AddMinutes(-10)
            });
            db.Devices.Add(new DeviceEntity
            {
                Serial = "CRON-OFFLINE-01",
                AssignedProxyId = "dcom-1",
                LastSeenUtc = DateTimeOffset.UtcNow.AddMinutes(-10)
            });
            await db.SaveChangesAsync();
        }

        var ks = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        await using var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        await using var offlineActor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor("CRON-OFFLINE-01", "Pixel", "Google", 1080, 2400, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            ks);
        // Leave offlineActor in DeviceLifecycleState.Offline (not bootstrapped)
        supervisor.Register(offlineActor);

        var proxyFactory = Substitute.For<IUpstreamProxyFactory>();
        var coord = new PcUsbNetworkCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            ks, supervisor,
            TestLoggerFactory.Create<PcUsbNetworkCoordinator>(),
            allowUnrootedVpnFallback: false,
            proxyFactoryOverride: proxyFactory);

        using var cron = new ProxyAutoRotationService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            coord, supervisor,
            TestLoggerFactory.Create<ProxyAutoRotationService>(),
            ks);

        var tickMethod = typeof(ProxyAutoRotationService).GetMethod("TickRotationCronAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)tickMethod.Invoke(cron, [CancellationToken.None])!;

        proxyFactory.DidNotReceive().Create("CRON-OFFLINE-01");
    }

    [Fact]
    public void RootTProxyBootstrapper_HealthProbeCommand_ChecksBinaryAndIptablesChains()
    {
        RootTProxyBootstrapper.ReadyMarker.Should().Be("/data/local/tmp/.bp_singbox_redirect_v2");
        RootTProxyBootstrapper.HealthProbeCommand.Should().Contain("pidof sing-box");
        RootTProxyBootstrapper.HealthProbeCommand.Should().Contain("BP_NAT_OUT");
        RootTProxyBootstrapper.HealthProbeCommand.Should().Contain("BP_FLT_OUT");
    }
}
