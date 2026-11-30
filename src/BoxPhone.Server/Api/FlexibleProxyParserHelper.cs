namespace BoxPhone.Server.Api;

internal static class FlexibleProxyParserHelper
{
    public static bool TryParse(
        string raw,
        out (string Host, int Port, string? User, string? Pass, string? RotationUrl, bool ExplicitHttp) result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('#')) return false;

        string[] mainAndRot = raw.Split('|', 2, StringSplitOptions.TrimEntries);
        string   line       = mainAndRot[0];
        string?  rotUrl     = mainAndRot.Length > 1 && !string.IsNullOrWhiteSpace(mainAndRot[1])
                                ? mainAndRot[1] : null;

        bool explicitHttp = line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                         || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        // Strip socks5:// or http:// scheme if pasted
        int schemeIdx = line.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0) line = line[(schemeIdx + 3)..];

        // Format A: user:pass@host:port
        int atIdx = line.LastIndexOf('@');
        if (atIdx > 0)
        {
            string authPart = line[..atIdx];
            string hostPart = line[(atIdx + 1)..];
            var hp = hostPart.Split(':');
            var up = authPart.Split(':', 2);
            if (hp.Length == 2 && int.TryParse(hp[1], out int p1))
            {
                result = (hp[0], p1, up[0], up.Length > 1 ? up[1] : null, rotUrl, explicitHttp);
                return true;
            }
        }

        // Format B: host:port or host:port:user:pass
        string[] parts = line.Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[1], out int port) && !string.IsNullOrWhiteSpace(parts[0]))
        {
            string? user = parts.Length >= 3 ? parts[2] : null;
            string? pass = parts.Length >= 4 ? string.Join(':', parts.Skip(3)) : null;
            result = (parts[0], port, user, pass, rotUrl, explicitHttp);
            return true;
        }

        return false;
    }
}
