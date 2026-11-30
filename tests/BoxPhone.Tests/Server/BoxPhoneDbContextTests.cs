// ===========================================================================
// BoxPhone.Tests.Server — BoxPhoneDbContext CRUD Tests
// Uses SQLite in-memory (:memory:) to avoid file I/O
// ===========================================================================
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BoxPhone.Tests.Server;

public sealed class BoxPhoneDbContextTests : IDisposable
{
    private readonly BoxPhoneDbContext _db;

    public BoxPhoneDbContextTests()
    {
        var opts = new DbContextOptionsBuilder<BoxPhoneDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        _db = new BoxPhoneDbContext(opts);
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Database.CloseConnection();
        _db.Dispose();
    }

    // -----------------------------------------------------------------------
    // DeviceEntity CRUD (PK = Serial)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DeviceEntity_CanInsertAndQuery()
    {
        var device = new DeviceEntity
        {
            Serial       = "SN-TEST-001",
            Model        = "SM-N960F",
            Manufacturer = "Samsung",
            ScreenWidth  = 1080,
            ScreenHeight = 2220,
            LastSeenUtc  = DateTimeOffset.UtcNow
        };

        _db.Devices.Add(device);
        await _db.SaveChangesAsync();

        var loaded = await _db.Devices.FirstOrDefaultAsync(d => d.Serial == "SN-TEST-001");
        loaded.Should().NotBeNull();
        loaded!.Model.Should().Be("SM-N960F");
        loaded.ScreenWidth.Should().Be(1080);
    }

    [Fact]
    public async Task DeviceEntity_CanUpdate_Notes()
    {
        var device = new DeviceEntity
        {
            Serial       = "SN-UPD-001",
            Model        = "SM-N960F",
            Manufacturer = "Samsung",
            ScreenWidth  = 1080,
            ScreenHeight = 2220,
            LastSeenUtc  = DateTimeOffset.UtcNow
        };
        _db.Devices.Add(device);
        await _db.SaveChangesAsync();

        device.Notes = "Test note updated";
        await _db.SaveChangesAsync();

        var loaded = await _db.Devices.FindAsync("SN-UPD-001");
        loaded!.Notes.Should().Be("Test note updated");
    }

    [Fact]
    public async Task DeviceEntity_CanDelete()
    {
        var device = new DeviceEntity
        {
            Serial       = "SN-DEL-001",
            Model        = "SM-N960F",
            Manufacturer = "Samsung",
            ScreenWidth  = 1080,
            ScreenHeight = 2220,
            LastSeenUtc  = DateTimeOffset.UtcNow
        };
        _db.Devices.Add(device);
        await _db.SaveChangesAsync();

        _db.Devices.Remove(device);
        await _db.SaveChangesAsync();

        var loaded = await _db.Devices.FirstOrDefaultAsync(d => d.Serial == "SN-DEL-001");
        loaded.Should().BeNull();
    }

    // -----------------------------------------------------------------------
    // ProxyProfileEntity CRUD
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ProxyProfileEntity_CanInsertAndQuery()
    {
        var profile = new ProxyProfileEntity
        {
            Name         = "Viettel-4G-Proxy",
            Type         = "ExternalSocks5",
            Host         = "proxy.viettel.com",
            Port         = 1080,
            Username     = "user",
            Password     = "pass",
            ResetLinkUrl = "https://api.reset.com/reset"
        };
        _db.ProxyProfiles.Add(profile);
        await _db.SaveChangesAsync();

        var loaded = await _db.ProxyProfiles.FirstOrDefaultAsync(p => p.Name == "Viettel-4G-Proxy");
        loaded.Should().NotBeNull();
        loaded!.Host.Should().Be("proxy.viettel.com");
        loaded.Type.Should().Be("ExternalSocks5");
    }

    // -----------------------------------------------------------------------
    // IpHistoryEntity CRUD
    // -----------------------------------------------------------------------

    [Fact]
    public async Task IpHistoryEntity_CanInsertAndQuery()
    {
        var history = new IpHistoryEntity
        {
            DeviceSerial = "SN-TEST-001",
            Ip           = "118.69.xxx.xxx",
            Asn          = "AS38731 Viettel",
            Isp          = "Viettel Mobile",
            LatencyMs    = 45,
            WasVerified  = true,
            TimestampUtc = DateTimeOffset.UtcNow
        };
        _db.IpHistory.Add(history);
        await _db.SaveChangesAsync();

        var records = await _db.IpHistory
            .Where(h => h.DeviceSerial == "SN-TEST-001")
            .ToListAsync();

        records.Should().ContainSingle();
        records[0].Ip.Should().Be("118.69.xxx.xxx");
        records[0].Asn.Should().Contain("Viettel");
        records[0].WasVerified.Should().BeTrue();
    }

    [Fact]
    public async Task IpHistoryEntity_MultipleRecords_CanQueryBySerial()
    {
        // Compute the GUID slice BEFORE the EF query — EF cannot translate C# range indexers to SQL.
        string guidPart = Guid.NewGuid().ToString("N").Substring(0, 8);
        string serial = $"SN-HIST-{guidPart}";
        for (int i = 0; i < 3; i++)
        {
            _db.IpHistory.Add(new IpHistoryEntity
            {
                DeviceSerial = serial,
                Ip           = $"2.2.2.{i}",
                Asn          = "AS38731",
                Isp          = "Viettel",
                LatencyMs    = 50 + i,
                TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-i)
            });
        }
        await _db.SaveChangesAsync();

        // SQLite EF provider cannot translate DateTimeOffset in ORDER BY.
        // Fetch all matching rows first, then sort on the client side.
        var records = (await _db.IpHistory
            .Where(h => h.DeviceSerial == serial)
            .ToListAsync())
            .OrderBy(h => h.TimestampUtc)
            .ToList();

        records.Should().HaveCount(3);
    }

    // -----------------------------------------------------------------------
    // WorkflowDefinitionEntity CRUD
    // -----------------------------------------------------------------------

    [Fact]
    public async Task WorkflowDefinitionEntity_CanInsertAndQuery()
    {
        var wf = new WorkflowDefinitionEntity
        {
            Name        = "Shopee Daily Check-in",
            TargetApp   = "shopee",
            JsonContent = "[{\"action\":\"tap\",\"target\":\"daily_checkin\"}]"
        };
        _db.Workflows.Add(wf);
        await _db.SaveChangesAsync();

        var loaded = await _db.Workflows
            .FirstOrDefaultAsync(w => w.Name == "Shopee Daily Check-in");

        loaded.Should().NotBeNull();
        loaded!.JsonContent.Should().Contain("daily_checkin");
        loaded.TargetApp.Should().Be("shopee");
    }
}
