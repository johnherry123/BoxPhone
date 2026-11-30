namespace BoxPhone.Server.Api;

internal static class FlexibleProxyParserHelper
{
    public static bool TryParse(
        string raw,
        out (string Host, int Port, string? User, string? Pass, string? RotationUrl, bool ExplicitHttp) result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith('#')) return false;

        string[] mainAndRot = raw.Split('|', 2, StringSplitOptions.TrimEntries);
        string   line       = mainAndRot[0].Trim();
        string?  rotUrl     = mainAndRot.Length > 1 && !string.IsNullOrWhiteSpace(mainAndRot[1])
                                ? mainAndRot[1] : null;

        if (string.IsNullOrWhiteSpace(line)) return false;

        bool explicitHttp = line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                         || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        // Strip socks5:// or http(s):// scheme if pasted
        int schemeIdx = line.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0) line = line[(schemeIdx + 3)..];

        // Try Format A: user:pass@host:port (including [ipv6]:port).
        // Only match Format A when the portion after LastIndexOf('@') actually parses as host:port
        // so passwords containing '@' in Format B (host:port:user:p@ss) are never misparsed!
        int atIdx = line.LastIndexOf('@');
        if (atIdx > 0 && TrySplitHostPort(line[(atIdx + 1)..], out string hostA, out int portA))
        {
            string authPart = line[..atIdx];
            var up = authPart.Split(':', 2);
            result = (hostA, portA, up[0], up.Length > 1 ? up[1] : null, rotUrl, explicitHttp);
            return true;
        }

        // Format B: host:port, host:port:user:pass, or [ipv6]:port[:user[:pass]]
        if (line.StartsWith('['))
        {
            int closeIdx = line.IndexOf(']');
            if (closeIdx > 1 && closeIdx + 2 < line.Length && line[closeIdx + 1] == ':')
            {
                string hostV6 = line[1..closeIdx].Trim();
                string rest   = line[(closeIdx + 2)..];
                var vp = rest.Split(':', 3);
                if (IsValidHost(hostV6) && int.TryParse(vp[0], out int portV6) && portV6 is >= 1 and <= 65535)
                {
                    string? userV6 = vp.Length >= 2 ? vp[1] : null;
                    string? passV6 = vp.Length >= 3 ? vp[2] : null;
                    result = (hostV6, portV6, userV6, passV6, rotUrl, explicitHttp);
                    return true;
                }
            }
            return false;
        }

        string[] parts = line.Split(':');
        if (parts.Length >= 2 &&
            IsValidHost(parts[0]) &&
            int.TryParse(parts[1], out int port) &&
            port is >= 1 and <= 65535)
        {
            string? user = parts.Length >= 3 ? parts[2] : null;
            string? pass = parts.Length >= 4 ? string.Join(':', parts.Skip(3)) : null;
            result = (parts[0].Trim(), port, user, pass, rotUrl, explicitHttp);
            return true;
        }

        return false;
    }

    private static bool TrySplitHostPort(string raw, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        raw = raw.Trim();

        if (raw.StartsWith('['))
        {
            int closeIdx = raw.IndexOf(']');
            if (closeIdx <= 1 || closeIdx + 2 >= raw.Length || raw[closeIdx + 1] != ':')
                return false;
            string h6 = raw[1..closeIdx].Trim();
            if (!IsValidHost(h6) || !int.TryParse(raw[(closeIdx + 2)..], out int p6) || p6 is < 1 or > 65535)
                return false;
            host = h6;
            port = p6;
            return true;
        }

        int colonIdx = raw.LastIndexOf(':');
        if (colonIdx <= 0 || raw.IndexOf(':') != colonIdx)
            return false;

        string h4 = raw[..colonIdx].Trim();
        if (!IsValidHost(h4) || !int.TryParse(raw[(colonIdx + 1)..], out int p4) || p4 is < 1 or > 65535)
            return false;
        host = h4;
        port = p4;
        return true;
    }

    private static bool IsValidHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        foreach (char c in host.Trim())
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
                return false;
        }
        return true;
    }
}
