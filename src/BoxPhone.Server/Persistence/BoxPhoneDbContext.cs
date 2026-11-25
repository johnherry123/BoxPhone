// ===========================================================================
// BoxPhone.Server.Persistence — EF Core DbContext + Entities
// SQLite WAL mode — applied on EVERY connection open via interceptor
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using BoxPhone.Server.Persistence.Entities;

namespace BoxPhone.Server.Persistence;

// ---------------------------------------------------------------------------
// WAL interceptor — fires on every new connection (EF Core 10)
// ---------------------------------------------------------------------------
internal sealed class SqliteWalInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyWal(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection,
        ConnectionEndEventData eventData, CancellationToken ct = default)
    {
        ApplyWal(connection);
        await base.ConnectionOpenedAsync(connection, eventData, ct);
    }

    private static void ApplyWal(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-65536;";
        cmd.ExecuteNonQuery();
    }
}

// ---------------------------------------------------------------------------
// DbContext
// ---------------------------------------------------------------------------
public sealed class BoxPhoneDbContext : DbContext
{
    public BoxPhoneDbContext(DbContextOptions<BoxPhoneDbContext> options) : base(options) { }

    public DbSet<DeviceEntity>             Devices       => Set<DeviceEntity>();
    public DbSet<ProxyProfileEntity>       ProxyProfiles => Set<ProxyProfileEntity>();
    public DbSet<IpHistoryEntity>          IpHistory     => Set<IpHistoryEntity>();
    public DbSet<WorkflowDefinitionEntity> Workflows     => Set<WorkflowDefinitionEntity>();
    public DbSet<ShareLinkEntity>          ShareLinks    => Set<ShareLinkEntity>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<DeviceEntity>(e =>
        {
            e.HasKey(d => d.Serial);
            e.Property(d => d.Serial).HasMaxLength(64);
        });

        mb.Entity<IpHistoryEntity>(e =>
        {
            e.HasKey(h => h.Id);
            e.HasIndex(h => new { h.DeviceSerial, h.TimestampUtc });
        });

        mb.Entity<ProxyProfileEntity>(e =>
        {
            e.HasKey(p => p.Id);
        });

        mb.Entity<WorkflowDefinitionEntity>(e =>
        {
            e.HasKey(w => w.Id);
        });

        mb.Entity<ShareLinkEntity>(e =>
        {
            e.HasKey(s => s.Id);
        });
    }
}

