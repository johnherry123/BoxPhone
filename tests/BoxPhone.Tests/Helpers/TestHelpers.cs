// ===========================================================================
// BoxPhone.Tests.Helpers — Shared Test Utilities
// ===========================================================================
namespace BoxPhone.Tests.Helpers;

/// <summary>Tạo ILogger<T> không làm gì (NullLogger) cho tests.</summary>
public static class TestLoggerFactory
{
    public static ILogger<T> Create<T>() =>
        Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
}

/// <summary>Tạo byte[] giả lập ADB response theo format "OKAY{hex4len}{data}".</summary>
public static class AdbTestHelper
{
    public static byte[] BuildOkayResponse(string data = "")
    {
        byte[] dataBytes = Encoding.UTF8.GetBytes(data);
        string lenHex    = $"{dataBytes.Length:X4}";
        byte[] prefix    = Encoding.ASCII.GetBytes("OKAY" + lenHex);
        byte[] result    = new byte[prefix.Length + dataBytes.Length];
        prefix.CopyTo(result, 0);
        dataBytes.CopyTo(result, prefix.Length);
        return result;
    }

    public static byte[] BuildFailResponse(string error) =>
        Encoding.ASCII.GetBytes($"FAIL{error.Length:X4}{error}");

    /// <summary>Build ADB device list string (tab-separated serial\tstate).</summary>
    public static string BuildDeviceList(params (string serial, string state)[] devices) =>
        string.Join("\n", devices.Select(d => $"{d.serial}\t{d.state}"));
}

/// <summary>Tạo H264NalUnit giả cho tests.</summary>
public static class NalTestHelper
{
    // Minimal IDR NAL unit (key frame): 00 00 00 01 65 xx...
    public static byte[] KeyFramePrefix = [0x00, 0x00, 0x00, 0x01, 0x65];
    // Delta frame: 00 00 01 41
    public static byte[] DeltaFramePrefix = [0x00, 0x00, 0x01, 0x41];

    public static H264NalUnit MakeKeyFrame(int extraBytes = 10, long pts = 1000)
    {
        byte[] data = new byte[KeyFramePrefix.Length + extraBytes];
        KeyFramePrefix.CopyTo(data, 0);
        return new H264NalUnit(data, pts, IsKeyFrame: true, Width: 1080, Height: 2220);
    }

    public static H264NalUnit MakeDeltaFrame(int extraBytes = 10, long pts = 2000)
    {
        byte[] data = new byte[DeltaFramePrefix.Length + extraBytes];
        DeltaFramePrefix.CopyTo(data, 0);
        return new H264NalUnit(data, pts, IsKeyFrame: false, Width: 1080, Height: 2220);
    }

    /// <summary>Build scrcpy binary frame: [8 BE PTS][4 BE size][data]</summary>
    public static byte[] BuildScrcpyFrame(H264NalUnit nal)
    {
        byte[] nalData = nal.Data.ToArray();
        byte[] frame   = new byte[12 + nalData.Length];
        // PTS big-endian 8 bytes
        for (int i = 7; i >= 0; i--) { frame[7 - i] = (byte)((nal.PresentationTimestampUs >> (i * 8)) & 0xFF); }
        // Size big-endian 4 bytes
        frame[8]  = (byte)(nalData.Length >> 24);
        frame[9]  = (byte)(nalData.Length >> 16);
        frame[10] = (byte)(nalData.Length >> 8);
        frame[11] = (byte)nalData.Length;
        nalData.CopyTo(frame, 12);
        return frame;
    }
}

/// <summary>SOCKS5 client helper cho integration tests.</summary>
public static class Socks5TestClient
{
    /// <summary>Gửi SOCKS5 CONNECT request (domain) tới stream.</summary>
    public static async ValueTask SendConnectAsync(Stream stream, string host, int port,
                                                   CancellationToken ct = default)
    {
        // Greeting: VER NMETHODS METHODS
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
        await stream.FlushAsync(ct);

        // Server response: VER METHOD
        byte[] greetResp = new byte[2];
        await ReadExactAsync(stream, greetResp, ct);

        // Connect request: VER CMD RSV ATYP DOMAIN PORT
        byte[] domainBytes = Encoding.ASCII.GetBytes(host);
        byte[] request = new byte[7 + domainBytes.Length];
        request[0] = 0x05;
        request[1] = 0x01;
        request[2] = 0x00;
        request[3] = 0x03; // ATYP = domain
        request[4] = (byte)domainBytes.Length;
        domainBytes.CopyTo(request, 5);
        request[5 + domainBytes.Length]     = (byte)(port >> 8);
        request[5 + domainBytes.Length + 1] = (byte)port;
        await stream.WriteAsync(request, ct);
        await stream.FlushAsync(ct);
    }

    private static async ValueTask ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        int r = 0;
        while (r < buf.Length) { int n = await s.ReadAsync(buf.AsMemory(r), ct); if (n == 0) throw new EndOfStreamException(); r += n; }
    }
}

/// <summary>Tạo TCP server giả để test client behavior.</summary>
public sealed class MockTcpServer : IDisposable
{
    private readonly TcpListener _listener;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public MockTcpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0); // Port = 0 → OS tự cấp
        _listener.Start();
    }

    public async Task<TcpClient> AcceptAsync(CancellationToken ct = default) =>
        await _listener.AcceptTcpClientAsync(ct);

    public void Dispose() => _listener.Stop();
}

