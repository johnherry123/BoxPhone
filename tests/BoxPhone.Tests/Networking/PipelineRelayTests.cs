// ===========================================================================
// BoxPhone.Tests.Networking — Pipeline Relay Tests
// ===========================================================================
using BoxPhone.Networking.Tunnel;

namespace BoxPhone.Tests.Networking;

public sealed class PipelineRelayTests
{
    // PipelineRelay is bidirectional (4 internal tasks).
    // Tests use MemoryStream as "upstream" so both read AND write work.

    [Fact]
    public async Task RelayAsync_ForwardsDataBothDirections()
    {
        // Client sends data → relay → upstream (MemoryStream captures it)
        string clientMsg   = "Hello from client";
        byte[] clientBytes = Encoding.UTF8.GetBytes(clientMsg);

        // clientStream: readable source (SingleSendStream) + writable sink (MemoryStream discard)
        var clientWriteSink = new MemoryStream();
        using var clientStream  = new BidirectionalStream(new SingleSendStream(clientBytes), clientWriteSink);
        // upstreamStream: readable (empty) + writable (captures relay output)
        var upstreamCapture = new MemoryStream();
        using var upstreamStream = new BidirectionalStream(new SingleSendStream([]), upstreamCapture);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await PipelineRelay.RelayAsync(clientStream, upstreamStream, cts.Token);

        // Data sent by client should appear in upstream capture
        byte[] captured = upstreamCapture.ToArray();
        captured.Should().NotBeEmpty("relay should forward client bytes to upstream");
        Encoding.UTF8.GetString(captured).Should().Be(clientMsg);
    }

    [Fact]
    public async Task RelayAsync_ReturnsPositiveByteCount()
    {
        string msg   = "test data 123";
        byte[] data  = Encoding.UTF8.GetBytes(msg);

        var capture = new MemoryStream();
        using var clientStream   = new BidirectionalStream(new SingleSendStream(data), new MemoryStream());
        using var upstreamStream = new BidirectionalStream(new SingleSendStream([]), capture);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        long bytes = await PipelineRelay.RelayAsync(clientStream, upstreamStream, cts.Token);

        // bytes = sum of both directions; at least clientBytes were transferred
        bytes.Should().BeGreaterThanOrEqualTo(data.Length,
            "relay should count bytes transferred");
    }

    [Fact]
    public async Task RelayAsync_HandlesEmptyStream_Gracefully()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var clientStream   = new BidirectionalStream(new SingleSendStream([]), new MemoryStream());
        using var upstreamStream = new BidirectionalStream(new SingleSendStream([]), new MemoryStream());

        // Both sides are empty — relay should complete without throwing
        long bytes = await PipelineRelay.RelayAsync(clientStream, upstreamStream, cts.Token);

        bytes.Should().Be(0, "no bytes transferred when both sides are empty");
    }

    [Fact]
    public async Task RelayAsync_CancellationToken_StopsRelay()
    {
        // Source that never ends
        using var cts = new CancellationTokenSource();
        using var clientStream   = new BidirectionalStream(new InfiniteStream(), new MemoryStream());
        using var upstreamStream = new BidirectionalStream(new InfiniteStream(), new MemoryStream());

        await cts.CancelAsync();

        // Should complete quickly after cancellation (not hang)
        var task = PipelineRelay.RelayAsync(clientStream, upstreamStream, cts.Token);
        await task.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task RelayAsync_ClientHalfClosesEarly_DoesNotTruncateLargeUpstreamDownload()
    {
        byte[] requestBytes  = Encoding.ASCII.GetBytes("GET /apk/shopee.apk HTTP/1.1\r\nHost: edgedl.me.gvt1.com\r\n\r\n");
        byte[] apkPayload    = new byte[512 * 1024]; // 512 KB multi-chunk payload
        Random.Shared.NextBytes(apkPayload);

        var clientReceiveSink = new MemoryStream();
        var upstreamReqSink   = new MemoryStream();

        using var clientStream   = new BidirectionalStream(new SingleSendStream(requestBytes), clientReceiveSink);
        using var upstreamStream = new BidirectionalStream(new ChunkedSlowReadStream(apkPayload, chunkSize: 32_768), upstreamReqSink);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        long total = await PipelineRelay.RelayAsync(clientStream, upstreamStream, cts.Token);

        upstreamReqSink.ToArray().Should().Equal(requestBytes);
        clientReceiveSink.ToArray().Should().Equal(apkPayload,
            because: "client half-closing after sending request must NEVER abort ongoing upstream APK download");
        total.Should().Be(requestBytes.Length + apkPayload.Length);
    }

    // -----------------------------------------------------------------------
    // Test stream helpers
    // -----------------------------------------------------------------------

    /// <summary>Wraps a readable + writable stream into a single bidirectional Stream.</summary>
    private sealed class BidirectionalStream(Stream readable, Stream writable) : Stream
    {
        public override bool CanRead  => true;
        public override bool CanWrite => true;
        public override bool CanSeek  => false;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
            => readable.ReadAsync(buf, ct);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buf, CancellationToken ct)
            => await writable.WriteAsync(buf, ct);

        public override int    Read(byte[] b, int o, int c)  => readable.Read(b, o, c);
        public override void   Write(byte[] b, int o, int c) => writable.Write(b, o, c);
        public override long   Seek(long o, SeekOrigin s)    => throw new NotSupportedException();
        public override void   SetLength(long v)              => throw new NotSupportedException();
        public override void   Flush()                        { }
        public override Task   FlushAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class SingleSendStream(byte[] data) : Stream
    {
        private bool _sent;
        public override bool CanRead  => true;
        public override bool CanWrite => false;
        public override bool CanSeek  => false;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
        {
            if (_sent) return 0; // EOF
            await Task.Yield();
            int len = Math.Min(data.Length, buf.Length);
            data.AsSpan(0, len).CopyTo(buf.Span);
            _sent = true;
            return len;
        }

        public override int    Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void   Write(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long   Seek(long o, SeekOrigin s)   => throw new NotSupportedException();
        public override void   SetLength(long v)             => throw new NotSupportedException();
        public override void   Flush() { }
    }

    private sealed class InfiniteStream : Stream
    {
        public override bool CanRead  => true;
        public override bool CanWrite => false;
        public override bool CanSeek  => false;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
        {
            await Task.Delay(10, ct);
            ct.ThrowIfCancellationRequested();
            buf.Span[0] = 0xAB;
            return 1;
        }

        public override int  Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s)    => throw new NotSupportedException();
        public override void SetLength(long v)             => throw new NotSupportedException();
        public override void Flush() { }
    }

    private sealed class ChunkedSlowReadStream(byte[] payload, int chunkSize) : Stream
    {
        private int _offset;
        public override bool CanRead  => true;
        public override bool CanWrite => false;
        public override bool CanSeek  => false;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
        {
            if (_offset >= payload.Length) return 0;
            await Task.Delay(2, ct);
            int take = Math.Min(Math.Min(chunkSize, payload.Length - _offset), buf.Length);
            payload.AsSpan(_offset, take).CopyTo(buf.Span);
            _offset += take;
            return take;
        }

        public override int  Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s)    => throw new NotSupportedException();
        public override void SetLength(long v)             => throw new NotSupportedException();
        public override void Flush() { }
    }
}
