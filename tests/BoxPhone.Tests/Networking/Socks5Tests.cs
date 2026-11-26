// ===========================================================================
// BoxPhone.Tests.Networking — SOCKS5 Handshake Tests
// ===========================================================================
using BoxPhone.Networking.Tunnel;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Networking;

public sealed class Socks5HandshakeTests
{
    // -----------------------------------------------------------------------
    // Server-side negotiate (client → server handshake handling)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Negotiate_IPv4_ReturnsCorrectTarget()
    {
        // Arrange: build SOCKS5 IPv4 request bytes
        byte[] request = BuildSocks5IpV4Request("93.184.216.34", 443);
        using var stream = new MemoryStream(request);
        using var pipe   = new DuplexMemoryStream(request);

        // Act
        var target = await Socks5Handshake.NegotiateAsync(pipe, CancellationToken.None);

        // Assert
        target.Should().NotBeNull();
        target!.Host.Should().Be("93.184.216.34");
        target.Port.Should().Be(443);
        target.IsDomainName.Should().BeFalse();
    }

    [Fact]
    public async Task Negotiate_Domain_ReturnsCorrectTarget_AndDoesNotResolveDns()
    {
        // CRITICAL: domain must be passed as-is (ATYP=0x03), NOT resolved locally
        byte[] request = BuildSocks5DomainRequest("shopee.vn", 443);
        using var pipe = new DuplexMemoryStream(request);

        var target = await Socks5Handshake.NegotiateAsync(pipe, CancellationToken.None);

        target.Should().NotBeNull();
        target!.Host.Should().Be("shopee.vn");
        target.Port.Should().Be(443);
        target.IsDomainName.Should().BeTrue("domain names must not be resolved locally");
    }

    [Fact]
    public async Task Negotiate_ReturnsNull_ForUnsupportedVersion()
    {
        // SOCKS4 request (version 0x04)
        byte[] request = [0x04, 0x01, 0x00, 0x50, 0x5D, 0xB8, 0xD8, 0x22, 0x00];
        using var pipe = new DuplexMemoryStream(request);

        var target = await Socks5Handshake.NegotiateAsync(pipe, CancellationToken.None);

        target.Should().BeNull("SOCKS4 should not be accepted");
    }

    [Fact]
    public async Task Negotiate_ReturnsNull_ForConnectCommandWithWrongCmd()
    {
        // BIND (0x02) instead of CONNECT (0x01)
        byte[] greeting = [0x05, 0x01, 0x00]; // SOCKS5, NoAuth
        byte[] request  = [0x05, 0x02, 0x00, 0x01, 93, 184, 216, 34, 0x01, 0xBB]; // BIND
        byte[] combined = [.. greeting, .. request];
        using var pipe  = new DuplexMemoryStream(combined);

        var target = await Socks5Handshake.NegotiateAsync(pipe, CancellationToken.None);

        target.Should().BeNull("BIND command should not be accepted");
    }

    [Fact]
    public async Task SendSuccessResponse_WritesCorrectBytes()
    {
        using var output = new MemoryStream();
        await Socks5Handshake.SendSuccessResponse(output, CancellationToken.None);

        byte[] written = output.ToArray();
        written[0].Should().Be(0x05, "VER = 5");
        written[1].Should().Be(0x00, "REP = 0 (success)");
        written[2].Should().Be(0x00, "RSV = 0");
        written[3].Should().Be(0x01, "ATYP = IPv4");
        written.Length.Should().Be(10, "SOCKS5 success response is 10 bytes");
    }

    [Fact]
    public async Task SendFailResponse_WritesNonZeroRepCode()
    {
        using var output = new MemoryStream();
        await Socks5Handshake.SendFailResponse(output, CancellationToken.None);

        byte[] written = output.ToArray();
        written[0].Should().Be(0x05);
        written[1].Should().NotBe(0x00, "fail response should have non-zero REP");
    }

    // -----------------------------------------------------------------------
    // Port encoding
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData(80)]
    [InlineData(443)]
    [InlineData(8080)]
    [InlineData(65535)]
    public async Task Negotiate_CorrectlyDecodesPort(int port)
    {
        byte[] request = BuildSocks5DomainRequest("example.com", port);
        using var pipe = new DuplexMemoryStream(request);

        var target = await Socks5Handshake.NegotiateAsync(pipe, CancellationToken.None);

        target.Should().NotBeNull();
        target!.Port.Should().Be(port);
    }

    [Fact]
    public async Task HevFwdUdp_InterleavedQuic443AndHttps65AndAaaa28_KeepsSessionAlive_AndSuppressesQuicAndIpv6()
    {
        const string serial = "FWD-UDP-MUX-001";
        var killSwitch = new BoxPhone.Networking.KillSwitch.HardKillSwitch(
            TestLoggerFactory.Create<BoxPhone.Networking.KillSwitch.HardKillSwitch>());
        killSwitch.EnsureDeviceRegistered(serial);
        killSwitch.Release(serial);

        var upstream = Substitute.For<IUpstreamProxy>();
        upstream.Type.Returns(ProxyType.ExternalHttp);

        using var tmp = new TcpListener(IPAddress.Loopback, 0);
        tmp.Start();
        int freePort = ((IPEndPoint)tmp.LocalEndpoint).Port;
        tmp.Stop();

        await using var bridge = new Socks5TunnelBridge(
            TestLoggerFactory.Create<Socks5TunnelBridge>(),
            upstream,
            killSwitch,
            serial,
            freePort);
        await bridge.StartAsync();

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, freePort);
            var stream = client.GetStream();

            // 1. Open hev-socks5-tunnel FWD_UDP session (CMD = 0x05)
            byte[] hs = [0x05, 0x01, 0x00, 0x05, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0];
            await stream.WriteAsync(hs);
            await stream.FlushAsync();

            byte[] hsReply = new byte[12]; // 2B method + 10B CMD reply
            await stream.ReadExactlyAsync(hsReply);
            hsReply[0].Should().Be(0x05);
            hsReply[3].Should().Be(0x00);

            // 2. Send a QUIC UDP packet (dstPort = 443) FIRST on the multiplexed FWD_UDP stream —
            //    bridge MUST NOT close the stream!
            byte[] quicFrame = WrapHevUdpIpv4Frame("142.250.199.14", 443, [0xC3, 0x00, 0x00, 0x01, 0x08]);
            await stream.WriteAsync(quicFrame);

            // 3. Immediately send QTYPE=65 (HTTPS / ALPN h3) & QTYPE=28 (AAAA) DNS queries on the SAME stream!
            byte[] httpsQuery = BuildDnsQueryPacket(0x1234, "play.googleapis.com", qtype: 65);
            byte[] aaaaQuery  = BuildDnsQueryPacket(0x5678, "edgedl.me.gvt1.com",  qtype: 28);
            await stream.WriteAsync(WrapHevUdpIpv4Frame("8.8.8.8", 53, httpsQuery));
            await stream.WriteAsync(WrapHevUdpIpv4Frame("8.8.8.8", 53, aaaaQuery));
            await stream.FlushAsync();

            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            byte[] reply1 = await ReadHevUdpIpv4PayloadAsync(stream, readCts.Token);
            byte[] reply2 = await ReadHevUdpIpv4PayloadAsync(stream, readCts.Token);

            var byTxId = new Dictionary<int, byte[]>
            {
                [(reply1[0] << 8) | reply1[1]] = reply1,
                [(reply2[0] << 8) | reply2[1]] = reply2
            };

            byTxId.Should().ContainKey(0x1234);
            byTxId.Should().ContainKey(0x5678);

            // Both must be QR=1, RCODE=0 (NOERROR), ANCOUNT=0, and ZERO upstream sockets opened!
            (byTxId[0x1234][2] & 0x80).Should().NotBe(0);
            (byTxId[0x1234][3] & 0x0F).Should().Be(0);
            ((byTxId[0x1234][6] << 8) | byTxId[0x1234][7]).Should().Be(0);

            (byTxId[0x5678][2] & 0x80).Should().NotBe(0);
            (byTxId[0x5678][3] & 0x0F).Should().Be(0);
            ((byTxId[0x5678][6] << 8) | byTxId[0x5678][7]).Should().Be(0);

            await upstream.DidNotReceive().ConnectUpstreamAsync(
                Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await bridge.StopAsync();
        }
    }

    private static byte[] BuildDnsQueryPacket(ushort txId, string domain, ushort qtype)
    {
        var bytes = new List<byte>
        {
            (byte)(txId >> 8), (byte)txId,
            0x01, 0x00, // RD=1
            0x00, 0x01, // QDCOUNT=1
            0x00, 0x00,
            0x00, 0x00,
            0x00, 0x00
        };
        foreach (string label in domain.Split('.'))
        {
            byte[] lb = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)lb.Length);
            bytes.AddRange(lb);
        }
        bytes.Add(0x00);
        bytes.Add((byte)(qtype >> 8));
        bytes.Add((byte)qtype);
        bytes.Add(0x00);
        bytes.Add(0x01); // IN
        return [.. bytes];
    }

    private static byte[] WrapHevUdpIpv4Frame(string dstIp, int dstPort, byte[] payload)
    {
        byte[] ip = IPAddress.Parse(dstIp).GetAddressBytes();
        byte[] frame = new byte[10 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        frame[2] = 10;   // hdrlen = 3 + 7 (IPv4 addr)
        frame[3] = 0x01; // ATYP = IPv4
        Buffer.BlockCopy(ip, 0, frame, 4, 4);
        frame[8] = (byte)(dstPort >> 8);
        frame[9] = (byte)dstPort;
        Buffer.BlockCopy(payload, 0, frame, 10, payload.Length);
        return frame;
    }

    private static async Task<byte[]> ReadHevUdpIpv4PayloadAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] hdr = new byte[10];
        await stream.ReadExactlyAsync(hdr, ct);
        int len = (hdr[0] << 8) | hdr[1];
        byte[] payload = new byte[len];
        await stream.ReadExactlyAsync(payload, ct);
        return payload;
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static byte[] BuildSocks5IpV4Request(string ip, int port)
    {
        byte[] ipBytes = IPAddress.Parse(ip).GetAddressBytes();
        return
        [
            // Greeting
            0x05, 0x01, 0x00,
            // Connect request: VER CMD RSV ATYP IP4 PORT
            0x05, 0x01, 0x00, 0x01,
            ipBytes[0], ipBytes[1], ipBytes[2], ipBytes[3],
            (byte)(port >> 8), (byte)port
        ];
    }

    private static byte[] BuildSocks5DomainRequest(string domain, int port)
    {
        byte[] domainBytes = Encoding.ASCII.GetBytes(domain);
        List<byte> req = [0x05, 0x01, 0x00]; // greeting
        req.AddRange([0x05, 0x01, 0x00, 0x03]); // VER CMD RSV ATYP=domain
        req.Add((byte)domainBytes.Length);
        req.AddRange(domainBytes);
        req.Add((byte)(port >> 8));
        req.Add((byte)port);
        return [.. req];
    }
}

/// <summary>Stream đọc từ byte[] cố định, ghi vào MemoryStream riêng.</summary>
internal sealed class DuplexMemoryStream : Stream
{
    private readonly MemoryStream _input;
    private readonly MemoryStream _output = new();

    public DuplexMemoryStream(byte[] inputData) => _input = new MemoryStream(inputData);

    public override bool CanRead  => true;
    public override bool CanWrite => true;
    public override bool CanSeek  => false;
    public override long Length   => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => _input.ReadAsync(buffer, offset, count, ct);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => _input.ReadAsync(buffer, ct);

    public override void Write(byte[] buffer, int offset, int count) => _output.Write(buffer, offset, count);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => _output.WriteAsync(buffer, offset, count, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        => _output.WriteAsync(buffer, ct);

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public byte[] WrittenBytes => _output.ToArray();
}

