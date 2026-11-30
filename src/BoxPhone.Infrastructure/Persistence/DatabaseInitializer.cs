// ===========================================================================
// BoxPhone.Server - Database creation + non-destructive migrations + seed
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    public static void Initialize(IServiceProvider services, string defaultApprovedTemplateId, string fullReinstallTemplateId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
        db.Database.EnsureCreated();

        string[] ddlStatements =
        [
            "CREATE TABLE IF NOT EXISTS ShareLinks (Id TEXT NOT NULL PRIMARY KEY, SecretKey TEXT NOT NULL, SecretKeyHash TEXT NOT NULL DEFAULT '', CustomerName TEXT NOT NULL, AllowedSerialsCsv TEXT NOT NULL, AllowControl INTEGER NOT NULL DEFAULT 0, IsActive INTEGER NOT NULL DEFAULT 1, ExpiresUtc TEXT NULL, CreatedUtc TEXT NOT NULL);",
            "CREATE TABLE IF NOT EXISTS ShopeeAccounts (Id TEXT NOT NULL PRIMARY KEY, Username TEXT NOT NULL, AssignedDeviceSerial TEXT NULL, UpdatedUtc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS IX_ShopeeAccounts_AssignedDeviceSerial ON ShopeeAccounts (AssignedDeviceSerial);",
            "CREATE TABLE IF NOT EXISTS ShopeeOrders (OrderSn TEXT NOT NULL PRIMARY KEY, TrackingNumber TEXT NULL, CarrierCode TEXT NOT NULL DEFAULT '', DeviceSerial TEXT NOT NULL DEFAULT '', AccountUsername TEXT NOT NULL DEFAULT '', ExitProxyIp TEXT NOT NULL DEFAULT '', OrderDateKey TEXT NOT NULL, Status INTEGER NOT NULL DEFAULT 0, RawStatusText TEXT NOT NULL DEFAULT '', IsFinalState INTEGER NOT NULL DEFAULT 0, SyncedToT3 INTEGER NOT NULL DEFAULT 0, T3ReconcileStatus TEXT NOT NULL DEFAULT 'Pending', T3ReconcileNote TEXT NOT NULL DEFAULT '', ProofImagePath TEXT NULL, CreatedUtc TEXT NOT NULL, LastCheckedUtc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS IX_ShopeeOrders_OrderDateKey_Status_DeviceSerial ON ShopeeOrders (OrderDateKey, Status, DeviceSerial);",
            "CREATE TABLE IF NOT EXISTS T3ReconcileTokens (Id TEXT NOT NULL PRIMARY KEY, PartnerName TEXT NOT NULL, TokenHash TEXT NOT NULL, DateFilter TEXT NULL, IsActive INTEGER NOT NULL DEFAULT 1, ExpiresUtc TEXT NOT NULL, CreatedUtc TEXT NOT NULL);",
            "CREATE TABLE IF NOT EXISTS ApprovedProfileTemplates (Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL, IsApproved INTEGER NOT NULL DEFAULT 0, TargetPackagesCsv TEXT NOT NULL DEFAULT 'com.shopee.vn', Locale TEXT NOT NULL DEFAULT 'vi-VN', DefaultTimezone TEXT NOT NULL DEFAULT 'Asia/Ho_Chi_Minh', RotateSsaidAndGaid INTEGER NOT NULL DEFAULT 1, ClearWebViewAndClipboard INTEGER NOT NULL DEFAULT 1, ForceReinstallApks INTEGER NOT NULL DEFAULT 1, AutoResetAfterOrderCaptured INTEGER NOT NULL DEFAULT 0, ApprovedBy TEXT NULL, ApprovedUtc TEXT NULL, CreatedUtc TEXT NOT NULL);",
            "CREATE TABLE IF NOT EXISTS SessionResetAudits (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, DeviceSerial TEXT NOT NULL, TemplateId TEXT NOT NULL, TemplateName TEXT NOT NULL, TriggerSource TEXT NOT NULL, FinalizedOrderSn TEXT NULL, OldIp TEXT NOT NULL, NewIp TEXT NOT NULL, NewIsp TEXT NOT NULL, SyncedTimezone TEXT NOT NULL, ReinstalledPackagesCsv TEXT NOT NULL, PlayStoreInstallerVerified INTEGER NOT NULL DEFAULT 0, InDeviceIpVerified INTEGER NOT NULL DEFAULT 0, AppLaunchAndFrameVerified INTEGER NOT NULL DEFAULT 0, Success INTEGER NOT NULL DEFAULT 0, FailedStep INTEGER NOT NULL DEFAULT 0, FailureReason TEXT NULL, DurationMs INTEGER NOT NULL DEFAULT 0, StartedUtc TEXT NOT NULL, CompletedUtc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS IX_SessionResetAudits_DeviceSerial_StartedUtc ON SessionResetAudits (DeviceSerial, StartedUtc);"
        ];
        foreach (string sql in ddlStatements)
        {
            db.Database.ExecuteSqlRaw(sql);
        }

        // Non-destructive column migrations checked via PRAGMA table_info so EF Core logs zero [ERR] messages!
        (string Table, string Column, string Definition)[] columnMigrations =
        [
            ("Devices",       "NetworkMode",                 "TEXT NOT NULL DEFAULT 'pc-proxy'"),
            ("Devices",       "TargetPackage",               "TEXT"),
            ("Devices",       "LastKnownIsp",                "TEXT"),
            ("Devices",       "LastKnownTimezone",           "TEXT"),
            ("Devices",       "ApprovedTemplateId",          "TEXT"),
            ("Devices",       "AutoResetAfterOrderCaptured", "INTEGER NOT NULL DEFAULT 0"),
            ("ProxyProfiles", "RotationUrl",                 "TEXT"),
            ("ProxyProfiles", "ModemGatewayIp",              "TEXT"),
            ("ProxyProfiles", "LocalNicIp",                  "TEXT"),
            ("ProxyProfiles", "AutoRotateMinutes",           "INTEGER NOT NULL DEFAULT 0"),
            ("ProxyProfiles", "LastPublicIp",                "TEXT"),
            ("ProxyProfiles", "LastIsp",                     "TEXT"),
            ("ProxyProfiles", "LastTimezone",                "TEXT"),
            ("ProxyProfiles", "IsHealthy",                   "INTEGER NOT NULL DEFAULT 1"),
            ("ProxyProfiles", "LastRotatedUtc",              "TEXT"),
            ("ShareLinks",               "SecretKeyHash",      "TEXT NOT NULL DEFAULT ''"),
            ("ShopeeOrders",             "T3ReconcileNote",    "TEXT NOT NULL DEFAULT ''"),
            ("ShopeeOrders",             "ProofImagePath",     "TEXT"),
            ("ApprovedProfileTemplates", "DefaultTimezone",    "TEXT NOT NULL DEFAULT 'Asia/Ho_Chi_Minh'"),
            ("ApprovedProfileTemplates", "ForceReinstallApks", "INTEGER NOT NULL DEFAULT 1")
        ];

        var rawConn = db.Database.GetDbConnection();
        bool openedHere = rawConn.State != System.Data.ConnectionState.Open;
        if (openedHere) rawConn.Open();
        try
        {
            var colsByTable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (table, col, def) in columnMigrations)
            {
                if (!colsByTable.TryGetValue(table, out var existingCols))
                {
                    existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using var checkCmd = rawConn.CreateCommand();
                    checkCmd.CommandText = $"PRAGMA table_info({table});";
                    using var reader = checkCmd.ExecuteReader();
                    while (reader.Read())
                        existingCols.Add(reader.GetString(1));
                    colsByTable[table] = existingCols;
                }

                if (!existingCols.Contains(col))
                {
                    using var alterCmd = rawConn.CreateCommand();
                    alterCmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {def};";
                    alterCmd.ExecuteNonQuery();
                    existingCols.Add(col);
                }
            }
        }
        finally
        {
            if (openedHere) rawConn.Close();
        }

        string[] postColumnStatements =
        [
            "UPDATE Devices SET NetworkMode = 'pc-proxy' WHERE NetworkMode = 'pc-direct';",
            "CREATE INDEX IF NOT EXISTS IX_Devices_AssignedProxyId ON Devices (AssignedProxyId);",
            "CREATE INDEX IF NOT EXISTS IX_Devices_LastKnownIp ON Devices (LastKnownIp);",
            "CREATE INDEX IF NOT EXISTS IX_ProxyProfiles_LocalNicIp ON ProxyProfiles (LocalNicIp);",
            "CREATE INDEX IF NOT EXISTS IX_IpHistory_DeviceSerial_TimestampUtc ON IpHistory (DeviceSerial, TimestampUtc);"
        ];
        foreach (string sql in postColumnStatements)
        {
            db.Database.ExecuteSqlRaw(sql);
        }

        var defaultTpl = db.ApprovedProfileTemplates.Find(defaultApprovedTemplateId);
        if (defaultTpl is null)
        {
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                          = defaultApprovedTemplateId,
                Name                        = "Shopee VN — Gỡ & Cài mới lại APK (Chuẩn CH Play · Chống F00)",
                IsApproved                  = true,
                TargetPackagesCsv           = "com.shopee.vn",
                Locale                      = "vi-VN",
                DefaultTimezone             = "Asia/Ho_Chi_Minh",
                RotateSsaidAndGaid          = true,
                ClearWebViewAndClipboard    = true,
                ForceReinstallApks          = true,
                AutoResetAfterOrderCaptured = false,
                ApprovedBy                  = "System",
                ApprovedUtc                 = DateTimeOffset.UtcNow,
                CreatedUtc                  = DateTimeOffset.UtcNow
            });
        }

        var reinstallTpl = db.ApprovedProfileTemplates.Find(fullReinstallTemplateId);
        if (reinstallTpl is null)
        {
            db.ApprovedProfileTemplates.Add(new ApprovedProfileTemplateEntity
            {
                Id                          = fullReinstallTemplateId,
                Name                        = "Shopee VN — Gỡ & Cài mới lại APK (Chuẩn B5)",
                IsApproved                  = true,
                TargetPackagesCsv           = "com.shopee.vn",
                Locale                      = "vi-VN",
                DefaultTimezone             = "Asia/Ho_Chi_Minh",
                RotateSsaidAndGaid          = true,
                ClearWebViewAndClipboard    = true,
                ForceReinstallApks          = true,
                AutoResetAfterOrderCaptured = false,
                ApprovedBy                  = "System",
                ApprovedUtc                 = DateTimeOffset.UtcNow,
                CreatedUtc                  = DateTimeOffset.UtcNow
            });
        }
        else if (!reinstallTpl.IsApproved)
        {
            reinstallTpl.IsApproved  = true;
            reinstallTpl.ApprovedBy  = "System";
            reinstallTpl.ApprovedUtc = DateTimeOffset.UtcNow;
        }
        db.SaveChanges();
    }
}
