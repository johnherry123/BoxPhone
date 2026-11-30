// ===========================================================================
// BoxPhone.Networking.Tunnel — SOCKS5 Handshake Handler
//
// RFC 1928 (SOCKS5) + RFC 1929 (Username/Password authentication).
//
// CRITICAL CONSTRAINT — DNS leak prevention:
//   When ATYP = 0x03 (domain name), the domain is NEVER resolved locally.
//   The raw domain bytes are returned as-is in Socks5Target.Host so that
//   the caller can pass them verbatim to the upstream SOCKS5 proxy.
//   This guarantees 100% DNS-over-proxy — no DNS queries ever leave the PC
//   through the default network interface.
// ===========================================================================
using System.Security.Cryptography;

namespace BoxPhone.Networking.Tunnel;

/// <summary>Parsed SOCKS5 target from the client's CONNECT or FWD_UDP request.</summary>
public sealed record Socks5Target(
    string Host,         // Raw domain name or IP string — never resolved
    int    Port,
    bool   IsDomainName  // true = ATYP 0x03 (must NOT be resolved locally)
)
{
    public byte Command { get; init; } = 0x01;
}

/// <summary>
/// Static helpers for the SOCKS5 server-side handshake.
/// Supports: NoAuth (0x00) and Username/Password (0x02).
/// IPv4, IPv6, and domain-name address types.
/// </summary>
public static class Socks5Handshake
{
    private const byte Ver5          = 0x05;
    private const byte NoAuth        = 0x00;
    private const byte UserPassAuth  = 0x02;
    private const byte NoAcceptable  = 0xFF;
    private const byte AuthVer       = 0x01;
    private const byte AuthSuccess   = 0x00;
    private const byte CmdConnect     = 0x01;
    private const byte CmdHevFwdUdp4  = 0x04; // legacy hev-socks5 UDP-in-TCP command
    private const byte CmdHevFwdUdp5  = 0x05; // current hev-socks5-tunnel (SocksTun) HEV_SOCKS5_CMD_FWD_UDP
    private const byte AtypIPv4      = 0x01;
    private const byte AtypDomain    = 0x03;
    private const byte AtypIPv6      = 0x04;
    private const byte RepSuccess    = 0x00;
    private const byte RepGenFail    = 0x01;
    private const byte RepNotAllowed = 0x02;

    /// <summary>Convenience overload: NegotiateAsync(stream, ct) with no server-side credentials.</summary>
    public static ValueTask<Socks5Target?> NegotiateAsync(Stream stream, CancellationToken ct)
        => NegotiateAsync(stream, credentials: null, ct);

    /// <summary>
    /// Performs the full server-side SOCKS5 handshake:
    /// method negotiation → optional auth → CONNECT request.
    /// Returns <c>null</c> on any protocol error (caller should close the socket).
    /// </summary>
    /// <param name="stream">Client's network stream.</param>
    /// <param name="credentials">Optional server credentials to validate (null = accept any).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async ValueTask<Socks5Target?> NegotiateAsync(
        Stream stream,
        Socks5ServerCredentials? credentials = null,
        CancellationToken ct = default)
    {
        byte[] verBuf = new byte[1];
        if (!await ReadExactAsync(stream, verBuf, ct)) return null;
        return await NegotiateAfterFirstByteAsync(verBuf[0], stream, credentials, ct);
    }

    public static async ValueTask<Socks5Target?> NegotiateAfterFirstByteAsync(
        byte firstByte,
        Stream stream,
        Socks5ServerCredentials? credentials = null,
        CancellationToken ct = default)
    {
        // ── Method selection ──────────────────────────────────────────────
        if (firstByte != Ver5) return null;
        byte[] nmethodsBuf = new byte[1];
        if (!await ReadExactAsync(stream, nmethodsBuf, ct)) return null;

        int nmethods = nmethodsBuf[0];
        if (nmethods == 0) return null;
        byte[] methods = new byte[nmethods];
        if (!await ReadExactAsync(stream, methods, ct)) return null;

        bool clientSupportsNoAuth   = Array.IndexOf(methods, NoAuth)      >= 0;
        bool clientSupportsUserPass = Array.IndexOf(methods, UserPassAuth) >= 0;

        bool needAuth = credentials is not null;

        byte chosenMethod;
        if (needAuth && clientSupportsUserPass)
            chosenMethod = UserPassAuth;
        else if (!needAuth && clientSupportsNoAuth)
            chosenMethod = NoAuth;
        else
        {
            // No acceptable method
            await stream.WriteAsync(new byte[] { Ver5, NoAcceptable }, ct);
            await stream.FlushAsync(ct);
            return null;
        }

        await stream.WriteAsync(new byte[] { Ver5, chosenMethod }, ct);
        await stream.FlushAsync(ct);

        // ── Username/Password authentication (RFC 1929) ───────────────────
        if (chosenMethod == UserPassAuth)
        {
            byte[] authHdr = new byte[2];
            if (!await ReadExactAsync(stream, authHdr, ct)) return null;
            if (authHdr[0] != AuthVer) return null;

            byte ulen = authHdr[1];
            byte[] uBytes = new byte[ulen];
            if (!await ReadExactAsync(stream, uBytes, ct)) return null;

            byte[] plenBuf = new byte[1];
            if (!await ReadExactAsync(stream, plenBuf, ct)) return null;
            byte[] pBytes = new byte[plenBuf[0]];
            if (!await ReadExactAsync(stream, pBytes, ct)) return null;

            string user = Encoding.UTF8.GetString(uBytes);
            string pass = Encoding.UTF8.GetString(pBytes);

            bool ok = credentials is not null
                      && CryptographicEquals(user, credentials.Username)
                      && CryptographicEquals(pass, credentials.Password);

            await stream.WriteAsync(
                new byte[] { AuthVer, ok ? AuthSuccess : (byte)0x01 }, ct);
            await stream.FlushAsync(ct);

            if (!ok) return null;
        }

        // ── CONNECT request ───────────────────────────────────────────────
        byte[] reqHdr = new byte[4];
        if (!await ReadExactAsync(stream, reqHdr, ct)) return null;

        if (reqHdr[0] != Ver5) return null;
        if (reqHdr[1] != CmdConnect && reqHdr[1] != CmdHevFwdUdp4 && reqHdr[1] != CmdHevFwdUdp5)
        {
            // Reject unsupported commands (BIND / raw UDP ASSOCIATE) cleanly
            await SendResponseAsync(stream, RepNotAllowed, ct);
            return null;
        }
        byte cmd  = reqHdr[1];
        // reqHdr[2] = RSV (must be 0x00, we ignore it for resilience)
        byte atyp = reqHdr[3];

        string host;
        switch (atyp)
        {
            case AtypIPv4:
            {
                byte[] ipBuf = new byte[4];
                if (!await ReadExactAsync(stream, ipBuf, ct)) return null;
                host = new IPAddress(ipBuf).ToString();
                break;
            }
            case AtypDomain:
            {
                // !! DO NOT resolve — pass domain bytes verbatim to upstream !!
                byte[] lenBuf = new byte[1];
                if (!await ReadExactAsync(stream, lenBuf, ct)) return null;
                if (lenBuf[0] == 0)
                {
                    await SendResponseAsync(stream, RepGenFail, ct);
                    return null;
                }
                byte[] domBuf = new byte[lenBuf[0]];
                if (!await ReadExactAsync(stream, domBuf, ct)) return null;
                host = Encoding.ASCII.GetString(domBuf); // safe: domains are ASCII
                break;
            }
            case AtypIPv6:
            {
                byte[] ip6Buf = new byte[16];
                if (!await ReadExactAsync(stream, ip6Buf, ct)) return null;
                host = new IPAddress(ip6Buf).ToString();
                break;
            }
            default:
                await SendResponseAsync(stream, RepGenFail, ct);
                return null;
        }

        byte[] portBuf = new byte[2];
        if (!await ReadExactAsync(stream, portBuf, ct)) return null;
        int port = (portBuf[0] << 8) | portBuf[1];

        return new Socks5Target(host, port, IsDomainName: atyp == AtypDomain) { Command = cmd };
    }

    /// <summary>Sends a SOCKS5 success response (REP=0x00, BND=0.0.0.0:0).</summary>
    public static ValueTask SendSuccessResponse(Stream stream, CancellationToken ct)
        => SendResponseAsync(stream, RepSuccess, ct);

    /// <summary>Sends a SOCKS5 general-failure response.</summary>
    public static ValueTask SendFailResponse(Stream stream, CancellationToken ct)
        => SendResponseAsync(stream, RepGenFail, ct);

    private static async ValueTask SendResponseAsync(Stream stream, byte rep, CancellationToken ct)
    {
        // VER REP RSV ATYP(IPv4) BND.ADDR(0.0.0.0) BND.PORT(0)
        byte[] resp = [Ver5, rep, 0x00, AtypIPv4, 0, 0, 0, 0, 0, 0];
        await stream.WriteAsync(resp, ct);
        await stream.FlushAsync(ct);
    }

    internal static async ValueTask<bool> ReadExactAsync(Stream stream, byte[] buf,
                                                           CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static bool CryptographicEquals(string a, string b)
    {
        byte[] ha = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        byte[] hb = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(ha, hb);
    }
}

/// <summary>Optional server-side credentials for inbound SOCKS5 auth (RFC 1929).</summary>
public sealed record Socks5ServerCredentials(string Username, string Password);
