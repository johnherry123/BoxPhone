using System.Buffers.Binary;
using BoxPhone.Android.Adb;
using BoxPhone.Android.Bootstrapping;
using BoxPhone.Android.Scrcpy;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Transport;

public sealed class Batch4AndroidTests
{
    [Fact]
    public async Task AdbSmartSocketClient_WriteHostMessage_RejectsEmptyAndOversizedCommands()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptSocketAsync();
        var client = new AdbSmartSocketClient(TestLoggerFactory.Create<AdbSmartSocketClient>(), "127.0.0.1", port);
        await using var session = await client.OpenSessionAsync(CancellationToken.None);
        using var server = await acceptTask;

        Func<Task> emptyAct = async () => await session.ExecuteHostCommandAsync(string.Empty, CancellationToken.None);
        await emptyAct.Should().ThrowAsync<ArgumentException>();

        Func<Task> hugeAct = async () => await session.ExecuteHostCommandAsync(new string('A', 70_000), CancellationToken.None);
        await hugeAct.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task AdbSmartSocketClient_SyncPush_ThrowsOnUnexpectedOpcodeOrServerFail()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var srv = await listener.AcceptSocketAsync();
            await using var ns = new NetworkStream(srv, ownsSocket: false);
            byte[] buf = new byte[4096];
            _ = await ns.ReadAsync(buf); // 0005sync:
            await ns.WriteAsync("OKAY"u8.ToArray());
            // Read until DONE
            while (true)
            {
                int n = await ns.ReadAsync(buf);
                if (n == 0) break;
                if (Encoding.ASCII.GetString(buf, 0, n).Contains("DONE", StringComparison.Ordinal))
                    break;
            }
            byte[] failMsg = "Read-only file system"u8.ToArray();
            byte[] resp = new byte[8 + failMsg.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(0, 4), (uint)SyncOpcode.Fail);
            BinaryPrimitives.WriteUInt32LittleEndian(resp.AsSpan(4, 4), (uint)failMsg.Length);
            failMsg.CopyTo(resp.AsSpan(8));
            await ns.WriteAsync(resp);
        });

        var client = new AdbSmartSocketClient(TestLoggerFactory.Create<AdbSmartSocketClient>(), "127.0.0.1", port);
        await using var session = await client.OpenSessionAsync(CancellationToken.None);
        Func<Task> act = async () => await session.SyncPushAsync(new byte[] { 1, 2, 3 }, "/system/bad.bin", 0x1A4, CancellationToken.None);
        await act.Should().ThrowAsync<AdbException>().WithMessage("*Read-only file system*");
        await serverTask;
    }

    private sealed class CancelOnFlushStream : MemoryStream
    {
        private CancellationTokenSource? _armedCts;

        public void ArmCancelOnNextFlush(CancellationTokenSource cts) => _armedCts = cts;

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await base.FlushAsync(cancellationToken);
            var cts = Interlocked.Exchange(ref _armedCts, null);
            cts?.Cancel();
        }
    }

    [Fact]
    public async Task ScrcpyControlSocket_IgnoresNonFiniteTouchAndReleasesKeyOnCancel()
    {
        using var ms = new CancelOnFlushStream();
        using var ctrl = new ScrcpyControlSocket(null, ms, TestLoggerFactory.Create<ScrcpyControlSocket>(), "SER-TEST");

        // Pre-seed UHID via reflection? Let's call InjectTouchViaUhidAsync first on valid touch to create UHID cleanly,
        // then test NaN touch does NOT write any bytes!
        await ctrl.InjectTouchAsync(new HardwareTouch(0, 0.5f, 0.5f, 100, TouchPhase.Begin), 1080, 2400);
        long lenBeforeNaN = ms.Length;
        lenBeforeNaN.Should().BeGreaterThan(0);

        await ctrl.InjectTouchAsync(new HardwareTouch(0, float.NaN, 0.5f, 100, TouchPhase.Move), 1080, 2400);
        await ctrl.InjectTouchAsync(new HardwareTouch(0, 0.5f, float.PositiveInfinity, 100, TouchPhase.End), 1080, 2400);
        ms.Length.Should().Be(lenBeforeNaN, because: "NaN/Infinity coordinates must be ignored safely");

        // Verify PressBackAsync sends Up even when canceled during delay
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        long beforeKey = ms.Length;
        Func<Task> act = async () => await ctrl.PressBackAsync(cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        // KeyDown wasn't sent if already canceled before write; deterministically cancel right after KeyDown flush
        // so Task.Delay is canceled cleanly under any host timer/CPU load and finally still emits KeyUp.
        using var cts2 = new CancellationTokenSource();
        ms.ArmCancelOnNextFlush(cts2);
        Func<Task> act2 = async () => await ctrl.PressBackAsync(cts2.Token);
        await act2.Should().ThrowAsync<OperationCanceledException>();
        ms.Length.Should().BeGreaterThan(beforeKey + 10, because: "KeyUp must still be emitted in finally when hold delay cancels");
    }

    [Fact]
    public void RootTProxyBootstrapper_BuildBootstrapRootScript_VerifiesGidAndAvoidsLocalTableMutation()
    {
        string script = RootTProxyBootstrapper.BuildBootstrapRootScript(1795851000L);
        script.Should().NotContain("table local");
        script.Should().Contain("Gid:");
        script.Should().Contain("23333");
    }

    [Fact]
    public async Task ScrcpyControlSocket_HonorsPressureRaw_AndCreatesKeyboardLazily()
    {
        using var ms = new MemoryStream();
        using var ctrl = new ScrcpyControlSocket(null, ms, TestLoggerFactory.Create<ScrcpyControlSocket>(), "SER-UHID");

        // Touch injects UHID id=1 without registering UHID keyboard id=2
        await ctrl.InjectTouchAsync(new HardwareTouch(0, 0.5f, 0.5f, 211, TouchPhase.Begin), 1080, 2340);
        byte[] touchBytes = ms.ToArray();
        // First message: UHID_CREATE for id=1
        touchBytes[0].Should().Be(AdbConstants.MsgUhidCreate);
        BinaryPrimitives.ReadUInt16BigEndian(touchBytes.AsSpan(1, 2)).Should().Be(1);
        int nameLen = touchBytes[7];
        Encoding.UTF8.GetString(touchBytes.AsSpan(8, nameLen)).Should().Be("qwerty2");
        int descLen = BinaryPrimitives.ReadUInt16BigEndian(touchBytes.AsSpan(8 + nameLen, 2));
        int createMsgLen = 10 + nameLen + descLen;
        // Second message: UHID_INPUT (type=13) with id=1 and pressure=211 at offset +6
        touchBytes[createMsgLen].Should().Be(AdbConstants.MsgUhidInput);
        touchBytes[createMsgLen + 6].Should().Be(211);
        touchBytes.Length.Should().Be(createMsgLen + 11, because: "keyboard id=2 must not be registered until keyboard input is needed");

        // Release sets pressure = 0
        long posBeforeEnd = ms.Length;
        await ctrl.InjectTouchAsync(new HardwareTouch(0, 0.5f, 0.5f, 211, TouchPhase.End), 1080, 2340);
        ms.ToArray()[(int)posBeforeEnd + 6].Should().Be(0);

        // Sending ASCII text lazily creates UHID keyboard (id=2) without colliding with qwerty2.idc
        long posBeforeText = ms.Length;
        await ctrl.SendTextSmartAsync("a", CancellationToken.None);
        byte[] textBytes = ms.ToArray()[(int)posBeforeText..];
        textBytes[0].Should().Be(AdbConstants.MsgUhidCreate);
        BinaryPrimitives.ReadUInt16BigEndian(textBytes.AsSpan(1, 2)).Should().Be(2);
        int kbNameLen = textBytes[7];
        string kbName = Encoding.UTF8.GetString(textBytes.AsSpan(8, kbNameLen));
        kbName.Should().Be("scrcpy-kbd");
        kbName.Should().NotBe("qwerty2", because: "qwerty2.idc sets keyboard.builtIn=1 and collides with Device 0");
    }

    [Fact]
    public async Task ScrcpyControlSocket_CreateUhidKeyboardAsync_IsIdempotent_AndAvoidsMidSessionHotplug()
    {
        using var ms = new MemoryStream();
        using var ctrl = new ScrcpyControlSocket(null, ms, TestLoggerFactory.Create<ScrcpyControlSocket>(), "SER-KB-PRE");

        await ctrl.CreateUhidDeviceAsync(CancellationToken.None);
        await ctrl.CreateUhidKeyboardAsync(CancellationToken.None);
        long lenAfterPreCreate = ms.Length;

        // Second call is a no-op
        await ctrl.CreateUhidKeyboardAsync(CancellationToken.None);
        ms.Length.Should().Be(lenAfterPreCreate);

        // Typing ASCII emits only UHID_INPUT (type=13), zero late UHID_CREATE hot-plug
        await ctrl.SendTextSmartAsync("a", CancellationToken.None);
        byte[] typedBytes = ms.ToArray()[(int)lenAfterPreCreate..];
        typedBytes[0].Should().Be(AdbConstants.MsgUhidInput);
        BinaryPrimitives.ReadUInt16BigEndian(typedBytes.AsSpan(1, 2)).Should().Be(2);
    }

    [Fact]
    public async Task ScrcpyVideoSocket_SessionResetMeta_ClearsStaleSpsPpsAndUpdatesDimensions()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptSocketAsync();
        using var clientSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await clientSock.ConnectAsync(IPAddress.Loopback, port);
        using var serverSock = await acceptTask;

        byte[] spsPps = [0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xE0, 0x1F];
        byte[] idr    = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88];

        var writerTask = Task.Run(async () =>
        {
            await using var ss = new NetworkStream(serverSock, ownsSocket: false);
            byte[] hdr = new byte[12];

            // 1. Pre-reset SPS/PPS config packet
            BinaryPrimitives.WriteUInt64BigEndian(hdr.AsSpan(0, 8), AdbConstants.ScrcpyConfigPacketFlag);
            BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(8, 4), spsPps.Length);
            await ss.WriteAsync(hdr);
            await ss.WriteAsync(spsPps);

            // 2. scrcpy 5.x session meta reset (0x80000001, width=1080, height=2340, zero payload)
            ulong resetMeta = (0x8000_0001UL << 32) | 1080UL;
            BinaryPrimitives.WriteUInt64BigEndian(hdr.AsSpan(0, 8), resetMeta);
            BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(8, 4), 2340);
            await ss.WriteAsync(hdr);

            // 3. Post-reset IDR keyframe
            BinaryPrimitives.WriteUInt64BigEndian(hdr.AsSpan(0, 8), 1000UL | AdbConstants.ScrcpyKeyFramePacketMask);
            BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(8, 4), idr.Length);
            await ss.WriteAsync(hdr);
            await ss.WriteAsync(idr);
            await ss.FlushAsync();
            serverSock.Shutdown(SocketShutdown.Send);
        });

        await using var clientStream = new NetworkStream(clientSock, ownsSocket: false);
        using var video = new ScrcpyVideoSocket(clientSock, clientStream, TestLoggerFactory.Create<ScrcpyVideoSocket>(), 720, 1560);
        await video.ReadLoopAsync(CancellationToken.None);
        await writerTask;

        var units = new List<H264NalUnit>();
        while (video.NalUnits.TryRead(out var u))
            units.Add(u);

        units.Should().HaveCount(2);
        units[0].PresentationTimestampUs.Should().Be(-1);
        units[1].PresentationTimestampUs.Should().Be(1000);
        units[1].Width.Should().Be(1080);
        units[1].Height.Should().Be(2340);
        units[1].Data.ToArray().Should().Equal(idr, because: "stale pre-reset SPS/PPS must be cleared when MediaCodec resets");
    }
}
