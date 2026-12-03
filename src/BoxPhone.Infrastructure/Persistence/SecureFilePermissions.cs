// ===========================================================================
// BoxPhone.Infrastructure.Persistence — SecureFilePermissions
//
// Restricts SQLite database files, WAL/SHM sidecars, and database backups to
// the current service/user account plus Administrators and SYSTEM on Windows
// (or chmod 0600 on Unix-like systems).
// ===========================================================================
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace BoxPhone.Infrastructure.Persistence;

public static class SecureFilePermissions
{
    public static void RestrictDatabaseFiles(string? dbFilePath, ILogger? log = null)
    {
        if (string.IsNullOrWhiteSpace(dbFilePath)
            || dbFilePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string full = Path.GetFullPath(dbFilePath);
        foreach (string candidate in new[] { full, full + "-wal", full + "-shm" })
        {
            if (File.Exists(candidate))
                RestrictToCurrentUserAndSystem(candidate, log);
        }
    }

    public static void RestrictToCurrentUserAndSystem(string filePath, ILogger? log = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        if (OperatingSystem.IsWindows())
        {
            RestrictWindowsFileAcl(filePath, log);
        }
        else
        {
            RestrictUnixFileMode(filePath, log);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindowsFileAcl(string filePath, ILogger? log)
    {
        var fi = new FileInfo(filePath);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new FileSystemAccessRule(
            adminSid, FileSystemRights.FullControl, AccessControlType.Allow));

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.AddAccessRule(new FileSystemAccessRule(
            systemSid, FileSystemRights.FullControl, AccessControlType.Allow));

        fi.SetAccessControl(security);
        log?.LogDebug("[Security] Applied restrictive owner/admin/SYSTEM ACL to {FilePath}.", filePath);
    }

    private static void RestrictUnixFileMode(string filePath, ILogger? log)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            log?.LogDebug("[Security] Applied 0600 Unix file permissions to {FilePath}.", filePath);
        }
    }
}
