// ===========================================================================
// BoxPhone.Infrastructure.Persistence — DatabaseMaintenanceService
//
// Safe online SQLite maintenance utilities for Production Readiness:
//   • Consistent live WAL backup via parameterized `VACUUM INTO $dest`
//   • Integrity verification (`PRAGMA quick_check` / `PRAGMA integrity_check`)
//   • Safe validated restore with SqliteConnection pool clear
//   • Bounded retention pruning for IpHistory, SessionResetAudits, ShareLinks,
//     and expired T3ReconcileTokens
// ===========================================================================
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BoxPhone.Infrastructure.Persistence;

public sealed record DatabaseIntegrityResult(
    bool   Healthy,
    string QuickCheckResult,
    string JournalMode,
    long   BusyTimeoutMs);

public sealed record DatabaseBackupResult(
    bool   Success,
    string FilePath,
    long   SizeBytes,
    string Message);

public sealed record DatabasePruneResult(
    int DeletedIpHistory,
    int DeletedResetAudits,
    int DeletedExpiredShares,
    int DeletedExpiredT3Tokens);

public sealed class DatabaseMaintenanceService
{
    private readonly IServiceScopeFactory            _scopeFactory;
    private readonly string                          _connectionString;
    private readonly ILogger<DatabaseMaintenanceService> _log;

    public DatabaseMaintenanceService(
        IServiceScopeFactory                scopeFactory,
        IConfiguration                      config,
        ILogger<DatabaseMaintenanceService> log)
    {
        _scopeFactory     = scopeFactory;
        _connectionString = config.GetConnectionString("Default") ?? "Data Source=boxphone.db";
        _log              = log;
    }

    public async Task<DatabaseIntegrityResult> CheckIntegrityAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        var conn = db.Database.GetDbConnection();
        bool opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) await conn.OpenAsync(ct);

        try
        {
            string quick = await ScalarStringAsync(conn, "PRAGMA quick_check;", ct);
            string journal = await ScalarStringAsync(conn, "PRAGMA journal_mode;", ct);
            long busy = await ScalarLongAsync(conn, "PRAGMA busy_timeout;", ct);
            bool healthy = string.Equals(quick.Trim(), "ok", StringComparison.OrdinalIgnoreCase);
            return new DatabaseIntegrityResult(healthy, quick.Trim(), journal.Trim(), busy);
        }
        finally
        {
            if (opened) await conn.CloseAsync();
        }
    }

    public async Task<DatabaseBackupResult> CreateBackupAsync(string backupDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory))
            throw new ArgumentException("Backup directory is required.", nameof(backupDirectory));

        string fullDir = Path.GetFullPath(backupDirectory);
        Directory.CreateDirectory(fullDir);

        string fileName = $"boxphone-backup-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.db";
        string destPath = Path.GetFullPath(Path.Combine(fullDir, fileName));
        if (!destPath.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Resolved backup path escaped target backup directory.");

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        // Enforce WAL busy timeout before VACUUM INTO snapshot
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout=5000;";
            await pragma.ExecuteNonQueryAsync(ct);
        }

        await using (var vacuum = conn.CreateCommand())
        {
            vacuum.CommandText = "VACUUM INTO $dest;";
            vacuum.Parameters.AddWithValue("$dest", destPath);
            await vacuum.ExecuteNonQueryAsync(ct);
        }

        // Verify the backup archive passes SQLite integrity check cleanly
        string verifyCs = new SqliteConnectionStringBuilder { DataSource = destPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        await using var verifyConn = new SqliteConnection(verifyCs);
        await verifyConn.OpenAsync(ct);
        string integrity = await ScalarStringAsync(verifyConn, "PRAGMA integrity_check;", ct);
        if (!string.Equals(integrity.Trim(), "ok", StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(destPath); } catch { }
            return new DatabaseBackupResult(false, destPath, 0, $"Backup failed integrity verification: {integrity}");
        }

        SecureFilePermissions.RestrictToCurrentUserAndSystem(destPath, _log);
        long size = new FileInfo(destPath).Length;
        _log.LogInformation("[DB] Created verified SQLite backup at {Path} ({Bytes} bytes).", destPath, size);
        return new DatabaseBackupResult(true, destPath, size, "Backup created and verified cleanly.");
    }

    public async Task<(bool Success, string Message)> RestoreFromBackupAsync(
        string backupFilePath,
        string targetDbFilePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupFilePath) || !File.Exists(backupFilePath))
            return (false, "Backup file does not exist.");
        if (string.IsNullOrWhiteSpace(targetDbFilePath))
            return (false, "Target database path is required.");

        string fullBackup = Path.GetFullPath(backupFilePath);
        string fullTarget = Path.GetFullPath(targetDbFilePath);

        string verifyCs = new SqliteConnectionStringBuilder { DataSource = fullBackup, Mode = SqliteOpenMode.ReadOnly }.ToString();
        await using (var verifyConn = new SqliteConnection(verifyCs))
        {
            await verifyConn.OpenAsync(ct);
            string integrity = await ScalarStringAsync(verifyConn, "PRAGMA integrity_check;", ct);
            if (!string.Equals(integrity.Trim(), "ok", StringComparison.OrdinalIgnoreCase))
                return (false, $"Refusing restore: backup integrity_check returned '{integrity}'.");
        }

        SqliteConnection.ClearAllPools();
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);

        foreach (string sidecar in new[] { fullTarget + "-wal", fullTarget + "-shm" })
        {
            if (File.Exists(sidecar))
                File.Delete(sidecar);
        }

        File.Copy(fullBackup, fullTarget, overwrite: true);

        string restoredCs = new SqliteConnectionStringBuilder { DataSource = fullTarget, Mode = SqliteOpenMode.ReadOnly }.ToString();
        await using (var chkConn = new SqliteConnection(restoredCs))
        {
            await chkConn.OpenAsync(ct);
            string postCheck = await ScalarStringAsync(chkConn, "PRAGMA integrity_check;", ct);
            if (!string.Equals(postCheck.Trim(), "ok", StringComparison.OrdinalIgnoreCase))
                return (false, $"Post-restore integrity_check failed: {postCheck}");

        SecureFilePermissions.RestrictDatabaseFiles(fullTarget, _log);
        }

        _log.LogWarning("[DB] Database restored cleanly from verified backup {Backup}.", fullBackup);
        return (true, "Database restored and verified.");
    }

    public async Task<DatabasePruneResult> PruneExpiredDataAsync(
        int ipHistoryRetentionDays  = 30,
        int resetAuditRetentionDays = 90,
        int expiredTokenGraceDays   = 7,
        CancellationToken ct        = default)
    {
        var now          = DateTimeOffset.UtcNow;
        var ipCutoff     = now.AddDays(-Math.Max(1, ipHistoryRetentionDays));
        var resetCutoff  = now.AddDays(-Math.Max(1, resetAuditRetentionDays));
        var tokenCutoff  = now.AddDays(-Math.Max(0, expiredTokenGraceDays));

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        int ipDel = await db.IpHistory
            .Where(x => x.TimestampUtc < ipCutoff)
            .ExecuteDeleteAsync(ct);

        int auditDel = await db.SessionResetAudits
            .Where(x => x.StartedUtc < resetCutoff)
            .ExecuteDeleteAsync(ct);

        int shareDel = await db.ShareLinks
            .Where(x => x.ExpiresUtc != null && x.ExpiresUtc < tokenCutoff)
            .ExecuteDeleteAsync(ct);

        int t3Del = await db.T3ReconcileTokens
            .Where(x => x.ExpiresUtc < tokenCutoff)
            .ExecuteDeleteAsync(ct);

        await tx.CommitAsync(ct);
        _log.LogInformation(
            "[DB] Pruned IpHistory={Ip}, ResetAudits={Audit}, ExpiredShares={Share}, ExpiredT3={T3}.",
            ipDel, auditDel, shareDel, t3Del);

        return new DatabasePruneResult(ipDel, auditDel, shareDel, t3Del);
    }

    private static async Task<string> ScalarStringAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        object? val = await cmd.ExecuteScalarAsync(ct);
        return val?.ToString() ?? string.Empty;
    }

    private static async Task<long> ScalarLongAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        object? val = await cmd.ExecuteScalarAsync(ct);
        return val is IConvertible c ? Convert.ToInt64(c) : 0L;
    }
}
