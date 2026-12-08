// ===========================================================================
// BoxPhone.Server.Auth — SecretGuard
// Refuses to boot outside Development with placeholder, too-short or REVOKED secrets.
// The revoked values were committed to a public repository once (commit a0cfc7e);
// only their SHA-256 fingerprints are kept here.
// ===========================================================================
using System.Security.Cryptography;

namespace BoxPhone.Server.Auth;

public static class SecretGuard
{
    private static readonly HashSet<string> RevokedSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        "877e021f046a1f572430fe51fcef043eb654e520d34fcf1f0ae1d38ab9906f16", // leaked JWT key
        "843c71393cf99f5a4e39c457479180ff2a2818bd344def3dc673f778749ed535", // leaked API key
    };

    private static readonly string[] PlaceholderMarkers =
    [
        "CHANGE_THIS", "SET_VIA_ENV", "DEV_SECRET", "dev-api-key", "boxphone-t3-default"
    ];

    /// <summary>Returns a human readable problem, or null when configured secrets are acceptable.</summary>
    public static string? Validate(
        string? jwtKey,
        string? apiKey,
        string? t3WebhookSecret = null,
        string? t3WebhookUrl = null,
        string? operatorApiKey = null,
        IEnumerable<string?>? extraOperatorApiKeys = null)
    {
        if (string.IsNullOrWhiteSpace(jwtKey) || jwtKey.Length < 32)
            return "Jwt:Key must be at least 32 characters.";
        if (IsPlaceholderOrRevoked(jwtKey))
            return "Jwt:Key is a placeholder or a revoked (previously leaked) value.";

        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length < 16)
            return "Auth:ApiKey must be at least 16 characters (default 'admin' is not allowed).";
        if (IsPlaceholderOrRevoked(apiKey))
            return "Auth:ApiKey is a placeholder or a revoked (previously leaked) value.";

        if (!string.IsNullOrWhiteSpace(operatorApiKey))
        {
            if (operatorApiKey.Length < 16 || IsPlaceholderOrRevoked(operatorApiKey))
                return "Auth:OperatorApiKey must be a strong non-placeholder key (>= 16 chars) when configured.";
            if (string.Equals(operatorApiKey, apiKey, StringComparison.Ordinal))
                return "Auth:OperatorApiKey must differ from Auth:ApiKey.";
        }

        if (extraOperatorApiKeys is not null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { apiKey };
            if (!string.IsNullOrWhiteSpace(operatorApiKey))
                seen.Add(operatorApiKey);

            foreach (string? extra in extraOperatorApiKeys)
            {
                if (string.IsNullOrWhiteSpace(extra))
                    continue;
                if (extra.Length < 16 || IsPlaceholderOrRevoked(extra))
                    return "Auth:Operators:*:ApiKey must be a strong non-placeholder key (>= 16 chars) when configured.";
                if (!seen.Add(extra))
                    return "Auth:Operators:*:ApiKey must be distinct from Auth:ApiKey and other operator keys.";
            }
        }

        if (!string.IsNullOrWhiteSpace(t3WebhookUrl))
        {
            if (string.IsNullOrWhiteSpace(t3WebhookSecret) || t3WebhookSecret.Length < 16 || IsPlaceholderOrRevoked(t3WebhookSecret))
                return "T3Integration:WebhookSecret must be a strong non-placeholder secret (>= 16 chars) when T3Integration:WebhookUrl is configured.";
        }

        return null;
    }

    public static void EnsureSafe(
        string? jwtKey,
        string? apiKey,
        string? t3WebhookSecret = null,
        string? t3WebhookUrl = null,
        string? operatorApiKey = null,
        IEnumerable<string?>? extraOperatorApiKeys = null)
    {
        string? problem = Validate(jwtKey, apiKey, t3WebhookSecret, t3WebhookUrl, operatorApiKey, extraOperatorApiKeys);
        if (problem is not null)
            throw new InvalidOperationException(
                $"Refusing to start with unsafe secrets: {problem} " +
                "Set them via environment variables (Jwt__Key, Auth__ApiKey) or the untracked " +
                "appsettings.Production.json (see appsettings.Production.example.json).");
    }

    private static bool IsPlaceholderOrRevoked(string value)
    {
        foreach (string marker in PlaceholderMarkers)
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return RevokedSha256.Contains(hash);
    }
}
