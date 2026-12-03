// ===========================================================================
// BoxPhone.Infrastructure.Persistence — LegacySecretMigrator
//
// Safely migrates legacy plaintext ShareLinks.SecretKey / missing
// SecretKeyHash and legacy plaintext ProxyProfiles.Password rows into DPAPI
// protected storage inside a single transaction. Fails closed if secure
// storage is unavailable and never logs credential values or hashes.
// ===========================================================================
using BoxPhone.Shared.Security;
using Microsoft.Extensions.Logging;

namespace BoxPhone.Infrastructure.Persistence;

public sealed record SecretMigrationReport(int MigratedShareLinks, int MigratedProxyProfiles, int BackfilledShareHashes);

public static class LegacySecretMigrator
{
    public static SecretMigrationReport MigrateLegacySecrets(BoxPhoneDbContext db, ILogger? log = null)
    {
        var shares = db.ShareLinks.ToList();
        var proxies = db.ProxyProfiles.ToList();

        bool needsShareWork = shares.Any(s =>
            ProxySecretProtector.RequiresProtection(s.SecretKey)
            || (!string.IsNullOrEmpty(s.SecretKey) && string.IsNullOrEmpty(s.SecretKeyHash)));

        bool needsProxyWork = proxies.Any(p => ProxySecretProtector.RequiresProtection(p.Password));

        if (!needsShareWork && !needsProxyWork)
            return new SecretMigrationReport(0, 0, 0);

        if (!ProxySecretProtector.IsSecureStorageAvailable)
        {
            throw new InvalidOperationException(
                "Legacy unprotected credentials exist in database, but secure storage (DPAPI) is unavailable. Refusing to start fail-open.");
        }

        int migratedShares = 0;
        int backfilledHashes = 0;
        int migratedProxies = 0;

        using var tx = db.Database.BeginTransaction();

        foreach (var share in shares)
        {
            if (string.IsNullOrEmpty(share.SecretKey))
                continue;

            bool hadPlaintextKey = ProxySecretProtector.RequiresProtection(share.SecretKey);
            bool missingHash = string.IsNullOrEmpty(share.SecretKeyHash);

            if (!hadPlaintextKey && !missingHash)
                continue;

            string plaintext = hadPlaintextKey
                ? share.SecretKey
                : ProxySecretProtector.Unprotect(share.SecretKey);

            if (string.IsNullOrEmpty(plaintext))
            {
                throw new InvalidOperationException(
                    $"ShareLink '{share.Id}' credential could not be resolved during secret migration.");
            }

            if (missingHash)
            {
                share.SecretKeyHash = ProxySecretProtector.ComputeSha256Hex(plaintext);
                backfilledHashes++;
            }

            if (hadPlaintextKey)
            {
                share.SecretKey = ProxySecretProtector.Protect(plaintext)
                    ?? throw new InvalidOperationException($"Protect returned null for ShareLink '{share.Id}'.");
                migratedShares++;
            }
        }

        foreach (var proxy in proxies)
        {
            if (!ProxySecretProtector.RequiresProtection(proxy.Password))
                continue;

            proxy.Password = ProxySecretProtector.Protect(proxy.Password)
                ?? throw new InvalidOperationException($"Protect returned null for ProxyProfile '{proxy.Id}'.");
            migratedProxies++;
        }

        db.SaveChanges();
        tx.Commit();

        log?.LogInformation(
            "[Security] Legacy credential migration completed safely: {ShareCount} ShareLinks encrypted, {HashCount} SecretKeyHash backfilled, {ProxyCount} ProxyProfiles encrypted.",
            migratedShares, backfilledHashes, migratedProxies);

        return new SecretMigrationReport(migratedShares, migratedProxies, backfilledHashes);
    }
}
