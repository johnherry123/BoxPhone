// ===========================================================================
// BoxPhone.Shared.Security — Shared input validation, SSRF protection,
// log secret redaction, and proxy credential protection (Windows DPAPI).
// ===========================================================================
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BoxPhone.Shared.Security;

public enum OutboundUrlPolicy
{
    /// <summary>Proxy vendor reset/rotation URL: HTTP/HTTPS only, no userinfo, no cloud metadata/link-local; allows LAN/loopback modems.</summary>
    ProxyResetLink,

    /// <summary>External partner webhook: HTTP/HTTPS only, no userinfo, no private/loopback/link-local/metadata IPs or internal hostnames.</summary>
    ExternalWebhook,

    /// <summary>Android browser launch URL: strictly HTTP/HTTPS, no control chars or dangerous intent/file/javascript schemes.</summary>
    DeviceBrowserUrl
}

public static partial class SecurityValidation
{
    public const int MaxApkUploadBytes = 250 * 1024 * 1024; // 250 MB safety cap

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceSerialRegex();

    [GeneratedRegex(@"^[0-9]{6,15}:[A-Za-z0-9_-]{20,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramBotTokenRegex();

    /// <summary>Validates ADB device serials and rejects path traversal, whitespace, control, or shell characters.</summary>
    public static bool IsValidDeviceSerial(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        if (serial.Length > 64) return false;
        if (serial.Contains("..", StringComparison.Ordinal)) return false;
        return DeviceSerialRegex().IsMatch(serial);
    }

    /// <summary>Validates Telegram Bot API token format without allowing path/query injection.</summary>
    public static bool IsValidTelegramBotToken(string? token)
        => !string.IsNullOrWhiteSpace(token) && TelegramBotTokenRegex().IsMatch(token.Trim());

    /// <summary>Verifies uploaded APK file extension, size bounds, and ZIP magic header (PK\x03\x04).</summary>
    public static bool IsValidApkUpload(string? fileName, ReadOnlySpan<byte> headerBytes, long length, out string? error)
    {
        error = null;
        if (length <= 4 || length > MaxApkUploadBytes)
        {
            error = $"Kích thước file APK không hợp lệ (cho phép 5B .. {MaxApkUploadBytes / (1024 * 1024)}MB).";
            return false;
        }

        string safeName = Path.GetFileName(fileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(safeName) || !safeName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            error = "Chỉ chấp nhận file định dạng .apk.";
            return false;
        }

        if (headerBytes.Length < 4 ||
            headerBytes[0] != 0x50 || headerBytes[1] != 0x4B ||
            headerBytes[2] != 0x03 || headerBytes[3] != 0x04)
        {
            error = "File tải lên không phải gói APK/ZIP hợp lệ.";
            return false;
        }

        return true;
    }

    /// <summary>Synchronously validates an outbound HTTP/HTTPS URL against the specified SSRF policy.</summary>
    public static bool ValidateOutboundHttpUrl(
        string? rawUrl,
        OutboundUrlPolicy policy,
        out Uri? parsedUri,
        out string? error)
    {
        parsedUri = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "URL trống.";
            return false;
        }

        string trimmed = rawUrl.Trim();
        if (trimmed.Length > 2048 || trimmed.Any(char.IsControl))
        {
            error = "URL chứa ký tự điều khiển hoặc vượt quá độ dài cho phép.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = "Định dạng URL không hợp lệ.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Scheme '{uri.Scheme}' không được phép (chỉ hỗ trợ HTTP/HTTPS).";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "URL không được chứa thông tin đăng nhập (user:pass@).";
            return false;
        }

        string host = uri.IdnHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "Thiếu hostname trong URL.";
            return false;
        }

        if (IsCloudMetadataHostname(host))
        {
            error = "URL trỏ tới địa chỉ metadata nội bộ bị chặn.";
            return false;
        }

        if (policy == OutboundUrlPolicy.ExternalWebhook && IsInternalHostname(host))
        {
            error = "Webhook bên thứ 3 không được trỏ tới hostname nội bộ/localhost.";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (!IsIpAllowedForPolicy(ip, policy, out error))
                return false;
        }

        parsedUri = uri;
        return true;
    }

    /// <summary>Validates URL and checks resolved DNS addresses (if resolvable) against the SSRF policy.</summary>
    public static async Task<(bool IsValid, Uri? Uri, string? Error)> ValidateOutboundHttpUrlAsync(
        string? rawUrl,
        OutboundUrlPolicy policy,
        CancellationToken ct = default)
    {
        if (!ValidateOutboundHttpUrl(rawUrl, policy, out var uri, out var syncErr) || uri is null)
            return (false, null, syncErr);

        if (policy == OutboundUrlPolicy.ExternalWebhook && uri.HostNameType == UriHostNameType.Dns)
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(TimeSpan.FromSeconds(2));
                var addresses = await Dns.GetHostAddressesAsync(uri.IdnHost, dnsCts.Token);
                foreach (var addr in addresses)
                {
                    if (!IsIpAllowedForPolicy(addr, policy, out var ipErr))
                        return (false, null, ipErr);
                }
            }
            catch (SocketException)
            {
                // Host may be unresolvable in isolated/mocked test environments; let HttpClient decide.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // DNS probe timed out; defer to HttpClient request timeout.
            }
        }

        return (true, uri, null);
    }

    /// <summary>Strips query parameters and embedded credentials from URLs before writing to logs.</summary>
    public static string RedactUrlSecrets(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return "[INVALID_OR_REDACTED_URL]";

        string portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        string queryPart = string.IsNullOrEmpty(uri.Query) ? string.Empty : "?[REDACTED]";
        return $"{uri.Scheme}://{uri.IdnHost}{portPart}{uri.AbsolutePath}{queryPart}";
    }

    private static bool IsCloudMetadataHostname(string host)
    {
        string h = host.TrimEnd('.').ToLowerInvariant();
        return h is "metadata.google.internal" or "metadata" or "metadata.azure.internal" or "instance-data";
    }

    private static bool IsInternalHostname(string host)
    {
        string h = host.TrimEnd('.').ToLowerInvariant();
        return h is "localhost" or "ip6-localhost" or "ip6-loopback"
            || h.EndsWith(".localhost", StringComparison.Ordinal)
            || h.EndsWith(".local", StringComparison.Ordinal)
            || h.EndsWith(".internal", StringComparison.Ordinal);
    }

    private static bool IsIpAllowedForPolicy(IPAddress rawIp, OutboundUrlPolicy policy, out string? error)
    {
        error = null;
        IPAddress ip = rawIp.IsIPv4MappedToIPv6 ? rawIp.MapToIPv4() : rawIp;

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            error = "Địa chỉ IP unspecified (0.0.0.0 / ::) không được phép.";
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            // Always block APIPA / cloud metadata link-local (169.254.0.0/16) and Alibaba metadata (100.100.100.200)
            if (b[0] == 169 && b[1] == 254)
            {
                error = "Địa chỉ Link-Local / Cloud Metadata (169.254.x.x) bị chặn vì lý do SSRF.";
                return false;
            }
            if (b[0] == 100 && b[1] == 100 && b[2] == 100 && b[3] == 200)
            {
                error = "Địa chỉ Cloud Metadata (100.100.100.200) bị chặn.";
                return false;
            }
            if (b[0] >= 224) // Multicast & reserved
            {
                error = "Địa chỉ IP multicast/reserved không được phép.";
                return false;
            }

            if (policy == OutboundUrlPolicy.ExternalWebhook)
            {
                bool isLoopback = b[0] == 127;
                bool isPrivate = b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);

                if (isLoopback || isPrivate)
                {
                    error = "Webhook bên thứ 3 không được phép trỏ tới IP nội bộ / loopback (SSRF protection).";
                    return false;
                }
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal)
            {
                error = "Địa chỉ IPv6 link-local/multicast/site-local bị chặn.";
                return false;
            }

            if (policy == OutboundUrlPolicy.ExternalWebhook)
            {
                byte[] b = ip.GetAddressBytes();
                bool isUla = (b[0] & 0xFE) == 0xFC; // fc00::/7 Unique Local Address
                if (IPAddress.IsLoopback(ip) || isUla)
                {
                    error = "Webhook bên thứ 3 không được phép trỏ tới IPv6 loopback/ULA nội bộ.";
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>
/// Encrypts proxy credentials at rest using Windows DPAPI (CurrentUser scope) with
/// transparent backward-compatible reads for legacy plaintext rows.
/// </summary>
public static class ProxySecretProtector
{
    public const string DpapiPrefix = "dpapi:v1:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BoxPhone.ProxyCredential.v1");
    private static readonly AsyncLocal<bool?> SecureStorageAvailabilityOverride = new();

    public static bool IsSecureStorageAvailable
        => SecureStorageAvailabilityOverride.Value ?? OperatingSystem.IsWindows();

    public static bool IsProtected(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(DpapiPrefix, StringComparison.Ordinal);

    public static bool RequiresProtection(string? value)
        => !string.IsNullOrEmpty(value) && !IsProtected(value);

    public static string ComputeSha256Hex(string secret)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(hash);
    }

    internal static IDisposable OverrideSecureStorageAvailabilityForTests(bool available)
    {
        bool? previous = SecureStorageAvailabilityOverride.Value;
        SecureStorageAvailabilityOverride.Value = available;
        return new AvailabilityResetScope(previous);
    }

    private sealed class AvailabilityResetScope(bool? previous) : IDisposable
    {
        public void Dispose() => SecureStorageAvailabilityOverride.Value = previous;
    }

    public static string? Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return plaintext;
        if (IsProtected(plaintext)) return plaintext;

        if (!IsSecureStorageAvailable)
        {
            throw new InvalidOperationException(
                "Secure credential storage (Windows DPAPI) is unavailable; refusing to persist plaintext secret.");
        }

        byte[] raw = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            byte[] cipher = DpapiNative.Protect(raw, Entropy);
            return DpapiPrefix + Convert.ToBase64String(cipher);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("Failed to protect credential using DPAPI.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (!IsProtected(stored)) return stored; // Caller compatibility before migration; DB startup enforces migration.

        if (!IsSecureStorageAvailable)
        {
            throw new InvalidOperationException(
                "Secure credential storage (Windows DPAPI) is unavailable; protected secret cannot be decrypted.");
        }

        byte[] cipher = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
        byte[] raw = DpapiNative.Unprotect(cipher, Entropy);
        try
        {
            return Encoding.UTF8.GetString(raw);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static class DpapiNative
    {
        private const int CryptProtectUiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            IntPtr szDataDescr,
            ref DataBlob pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            ref DataBlob pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[] Protect(byte[] plainBytes, byte[] entropyBytes)
            => Transform(plainBytes, entropyBytes, protect: true);

        public static byte[] Unprotect(byte[] cipherBytes, byte[] entropyBytes)
            => Transform(cipherBytes, entropyBytes, protect: false);

        private static byte[] Transform(byte[] inputBytes, byte[] entropyBytes, bool protect)
        {
            var inBlob = default(DataBlob);
            var entBlob = default(DataBlob);
            var outBlob = default(DataBlob);

            try
            {
                inBlob = AllocBlob(inputBytes);
                entBlob = AllocBlob(entropyBytes);

                bool ok = protect
                    ? CryptProtectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new CryptographicException($"Windows DPAPI {(protect ? "CryptProtectData" : "CryptUnprotectData")} failed with Win32 error {err}.");
                }

                byte[] result = new byte[outBlob.cbData];
                if (outBlob.cbData > 0)
                    Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                FreeInputBlob(ref inBlob);
                FreeInputBlob(ref entBlob);
                if (outBlob.pbData != IntPtr.Zero)
                {
                    if (!protect && outBlob.cbData > 0)
                        ZeroNativeMemory(outBlob.pbData, outBlob.cbData);
                    LocalFree(outBlob.pbData);
                }
            }
        }

        private static DataBlob AllocBlob(byte[] bytes)
        {
            if (bytes.Length == 0)
                return new DataBlob { cbData = 0, pbData = IntPtr.Zero };

            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return new DataBlob { cbData = bytes.Length, pbData = ptr };
        }

        private static void FreeInputBlob(ref DataBlob blob)
        {
            if (blob.pbData == IntPtr.Zero) return;
            if (blob.cbData > 0) ZeroNativeMemory(blob.pbData, blob.cbData);
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }

        private static void ZeroNativeMemory(IntPtr ptr, int length)
        {
            for (int i = 0; i < length; i++)
                Marshal.WriteByte(ptr, i, 0);
        }
    }
}
