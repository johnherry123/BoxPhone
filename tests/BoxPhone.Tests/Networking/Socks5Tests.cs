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

