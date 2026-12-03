// ===========================================================================
// BoxPhone.Infrastructure.Persistence — EF Core DbContext + Entities
// SQLite WAL mode — applied on EVERY connection open via interceptor
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Data.Common;
using System.Globalization;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Infrastructure.Persistence;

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
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-65536;";
        await cmd.ExecuteNonQueryAsync(ct);
        await base.ConnectionOpenedAsync(connection, eventData, ct);
    }

    private static void ApplyWal(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-65536;";
        cmd.ExecuteNonQuery();
    }
}

internal sealed class UtcDateTimeOffsetConverter : ValueConverter<DateTimeOffset, string>
{
    public UtcDateTimeOffsetConverter()
        : base(
            v => v.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture),
            s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal))
    { }
}

// ---------------------------------------------------------------------------
// DbContext
// ---------------------------------------------------------------------------
public sealed class BoxPhoneDbContext : DbContext
{
    public BoxPhoneDbContext(DbContextOptions<BoxPhoneDbContext> options) : base(options) { }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>();
    }

    public DbSet<DeviceEntity>             Devices           => Set<DeviceEntity>();
    public DbSet<ProxyProfileEntity>       ProxyProfiles     => Set<ProxyProfileEntity>();
    public DbSet<IpHistoryEntity>          IpHistory         => Set<IpHistoryEntity>();
    public DbSet<WorkflowDefinitionEntity> Workflows         => Set<WorkflowDefinitionEntity>();
    public DbSet<ShareLinkEntity>          ShareLinks        => Set<ShareLinkEntity>();
    public DbSet<ShopeeAccountEntity>                  ShopeeAccounts                  => Set<ShopeeAccountEntity>();
    public DbSet<ShopeeAccountAssignmentHistoryEntity> ShopeeAccountAssignmentHistory  => Set<ShopeeAccountAssignmentHistoryEntity>();
    public DbSet<ShopeeOrderEntity>                    ShopeeOrders                    => Set<ShopeeOrderEntity>();
    public DbSet<T3ReconcileTokenEntity>               T3ReconcileTokens               => Set<T3ReconcileTokenEntity>();
    public DbSet<T3DeliveryHistoryEntity>              T3DeliveryHistories             => Set<T3DeliveryHistoryEntity>();
    public DbSet<T3ReconcileFeedbackEntity>            T3ReconcileFeedbacks            => Set<T3ReconcileFeedbackEntity>();
    public DbSet<ApprovedProfileTemplateEntity>        ApprovedProfileTemplates        => Set<ApprovedProfileTemplateEntity>();
    public DbSet<SessionResetAuditEntity>              SessionResetAudits              => Set<SessionResetAuditEntity>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<DeviceEntity>(e =>
        {
            e.HasKey(d => d.Serial);
            e.Property(d => d.Serial).HasMaxLength(64);
            e.HasIndex(d => d.AssignedProxyId);
            e.HasIndex(d => d.LastKnownIp);
        });

        mb.Entity<IpHistoryEntity>(e =>
        {
            e.HasKey(h => h.Id);
            e.HasIndex(h => new { h.DeviceSerial, h.TimestampUtc });
        });

        mb.Entity<ProxyProfileEntity>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.LocalNicIp);
        });

        mb.Entity<WorkflowDefinitionEntity>(e =>
        {
            e.HasKey(w => w.Id);
        });

        mb.Entity<ShareLinkEntity>(e =>
        {
            e.HasKey(s => s.Id);
        });

        mb.Entity<ShopeeAccountEntity>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.Id).HasMaxLength(64);
            e.Property(a => a.Username).HasMaxLength(128);
            e.Property(a => a.CustomerName).HasMaxLength(128);
            e.Property(a => a.AssignedDeviceSerial).HasMaxLength(64);
            e.HasIndex(a => a.AssignedDeviceSerial);
        });

        mb.Entity<ShopeeAccountAssignmentHistoryEntity>(e =>
        {
            e.HasKey(h => h.Id);
            e.Property(h => h.DeviceSerial).HasMaxLength(64);
            e.Property(h => h.Username).HasMaxLength(128);
            e.Property(h => h.CustomerName).HasMaxLength(128);
            e.Property(h => h.Action).HasMaxLength(32);
            e.Property(h => h.ActorName).HasMaxLength(128);
            e.HasIndex(h => new { h.DeviceSerial, h.AssignedUtc });
            e.HasIndex(h => new { h.Username, h.AssignedUtc });
        });

        mb.Entity<ShopeeOrderEntity>(e =>
        {
            e.HasKey(o => o.OrderSn);
            e.Property(o => o.OrderSn).HasMaxLength(32);
            e.Property(o => o.TrackingNumber).HasMaxLength(64);
            e.Property(o => o.CarrierCode).HasMaxLength(16);
            e.Property(o => o.DeviceSerial).HasMaxLength(64);
            e.Property(o => o.AccountUsername).HasMaxLength(128);
            e.Property(o => o.CustomerName).HasMaxLength(128);
            e.Property(o => o.ExitProxyIp).HasMaxLength(64);
            e.Property(o => o.OrderDateKey).HasMaxLength(16);
            e.Property(o => o.T3InternalState).HasMaxLength(32);
            e.Property(o => o.T3DeliveryState).HasMaxLength(32);
            e.Property(o => o.T3AcknowledgmentState).HasMaxLength(32);
            e.Property(o => o.LastT3DeliveryId).HasMaxLength(64);
            e.HasIndex(o => new { o.OrderDateKey, o.Status, o.DeviceSerial });
            e.HasIndex(o => new { o.OrderDateKey, o.AccountUsername, o.DeviceSerial });
        });

        mb.Entity<T3DeliveryHistoryEntity>(e =>
        {
            e.HasKey(h => h.DeliveryId);
            e.Property(h => h.DeliveryId).HasMaxLength(64);
            e.Property(h => h.OrderDateKey).HasMaxLength(16);
            e.Property(h => h.DeliveryStatus).HasMaxLength(32);
            e.Property(h => h.InternalReconciliationState).HasMaxLength(32);
            e.Property(h => h.TriggeredBy).HasMaxLength(128);
            e.HasIndex(h => new { h.OrderDateKey, h.CreatedUtc });
        });

        mb.Entity<T3ReconcileFeedbackEntity>(e =>
        {
            e.HasKey(f => f.Id);
            e.Property(f => f.OrderSn).HasMaxLength(32);
            e.Property(f => f.OrderDateKey).HasMaxLength(16);
            e.Property(f => f.PartnerTokenId).HasMaxLength(32);
            e.Property(f => f.PartnerName).HasMaxLength(128);
            e.Property(f => f.Decision).HasMaxLength(32);
            e.Property(f => f.IdempotencyKey).HasMaxLength(128);
            e.HasIndex(f => new { f.OrderSn, f.CreatedUtc });
            e.HasIndex(f => new { f.OrderSn, f.IdempotencyKey }).IsUnique();
        });

        mb.Entity<T3ReconcileTokenEntity>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasMaxLength(32);
            e.Property(t => t.PartnerName).HasMaxLength(128);
            e.Property(t => t.TokenHash).HasMaxLength(128);
            e.Property(t => t.DateFilter).HasMaxLength(16);
        });

        mb.Entity<ApprovedProfileTemplateEntity>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasMaxLength(64);
            e.Property(t => t.Name).HasMaxLength(128);
            e.Property(t => t.TargetPackagesCsv).HasMaxLength(512);
            e.Property(t => t.Locale).HasMaxLength(32);
            e.Property(t => t.DefaultTimezone).HasMaxLength(64);
        });

        mb.Entity<SessionResetAuditEntity>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.DeviceSerial).HasMaxLength(64);
            e.Property(a => a.TemplateId).HasMaxLength(64);
            e.HasIndex(a => new { a.DeviceSerial, a.StartedUtc });
        });
    }
}

