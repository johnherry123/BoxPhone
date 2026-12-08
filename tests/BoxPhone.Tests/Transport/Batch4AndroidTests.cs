using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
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
        // First message: UHID_CREATE for id=1 -> physical touch digitizer (synaptics_dsx, VID=0x06CB, PID=0x7E7E)
        touchBytes[0].Should().Be(AdbConstants.MsgUhidCreate);
        BinaryPrimitives.ReadUInt16BigEndian(touchBytes.AsSpan(1, 2)).Should().Be(1);
        BinaryPrimitives.ReadUInt16BigEndian(touchBytes.AsSpan(3, 2)).Should().Be(AdbConstants.DefaultUhidTouchVendorId);
        BinaryPrimitives.ReadUInt16BigEndian(touchBytes.AsSpan(5, 2)).Should().Be(AdbConstants.DefaultUhidTouchProductId);
        int nameLen = touchBytes[7];
        string touchName = Encoding.UTF8.GetString(touchBytes.AsSpan(8, nameLen));
        touchName.Should().Be("synaptics_dsx").And.NotBe("qwerty2");
        int descLen = BinaryPrimitives.ReadUInt16BigEndian(touchBytes.AsSpan(8 + nameLen, 2));
        int createMsgLen = 10 + nameLen + descLen;
        // Second message: UHID_INPUT (type=13, 8-byte Multi-Touch report):
        //   +5 flags(1=TipSwitch), +6 contactId(0), +7 pressure(211), +8..11 X/Y, +12 contactCount(1)
        touchBytes[createMsgLen].Should().Be(AdbConstants.MsgUhidInput);
        touchBytes[createMsgLen + 5].Should().Be(1);
        touchBytes[createMsgLen + 6].Should().Be(0);
        touchBytes[createMsgLen + 7].Should().Be(211);
        touchBytes[createMsgLen + 12].Should().Be(1);
        touchBytes.Length.Should().Be(createMsgLen + 13, because: "keyboard id=2 must not be registered until keyboard input is needed");

        // Release sets TipSwitch = 0 and pressure = 0
        long posBeforeEnd = ms.Length;
        await ctrl.InjectTouchAsync(new HardwareTouch(0, 0.5f, 0.5f, 211, TouchPhase.End), 1080, 2340);
        ms.ToArray()[(int)posBeforeEnd + 5].Should().Be(0);
        ms.ToArray()[(int)posBeforeEnd + 7].Should().Be(0);

        // Sending ASCII text lazily creates UHID keyboard (id=2 -> gpio-keys, VID=0x0001, PID=0x0001)
        long posBeforeText = ms.Length;
        await ctrl.SendTextSmartAsync("a", CancellationToken.None);
        byte[] textBytes = ms.ToArray()[(int)posBeforeText..];
        textBytes[0].Should().Be(AdbConstants.MsgUhidCreate);
        BinaryPrimitives.ReadUInt16BigEndian(textBytes.AsSpan(1, 2)).Should().Be(2);
        BinaryPrimitives.ReadUInt16BigEndian(textBytes.AsSpan(3, 2)).Should().Be(AdbConstants.DefaultUhidKeyboardVendorId);
        BinaryPrimitives.ReadUInt16BigEndian(textBytes.AsSpan(5, 2)).Should().Be(AdbConstants.DefaultUhidKeyboardProductId);
        int kbNameLen = textBytes[7];
        string kbName = Encoding.UTF8.GetString(textBytes.AsSpan(8, kbNameLen));
        kbName.Should().Be("gpio-keys").And.NotBe("scrcpy-kbd").And.NotBe("qwerty2");
    }

    [Fact]
    public void UhidHardwareProfile_Resolve_AssignsPhysicalControllersAndBusI2c()
    {
        var pixel = UhidHardwareProfile.Resolve("Pixel 3 XL", "Google");
        pixel.TouchName.Should().Be("synaptics_dsx");
        pixel.TouchVendorId.Should().Be(0x06CB);
        pixel.TouchProductId.Should().Be(0x7E7E);
        pixel.KeyboardName.Should().Be("gpio-keys");
        pixel.BusType.Should().Be(AdbConstants.UhidBusI2c);

        var samsung = UhidHardwareProfile.Resolve("SM-N960F", "samsung");
        samsung.TouchName.Should().Be("sec_touchscreen");
        samsung.TouchVendorId.Should().Be(0x04E8);

        var xiaomi = UhidHardwareProfile.Resolve("Redmi Note 8", "Xiaomi");
        xiaomi.TouchName.Should().Be("fts_ts");
        xiaomi.TouchVendorId.Should().Be(0x0483);

        var overridden = UhidHardwareProfile.Resolve(
            "Pixel 3 XL",
            "Google",
            modelTouchOverrides: new Dictionary<string, string> { ["Pixel 3 XL"] = "goodix_ts" },
            keyboardNameOverride: "qpnp_pon");
        overridden.TouchName.Should().Be("goodix_ts");
        overridden.TouchVendorId.Should().Be(0x27C6);
        overridden.KeyboardName.Should().Be("qpnp_pon");
    }

    [Fact]
    public void ScrcpyServerJar_UsesBusI2c_AndHasValidDexHeaders()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BoxPhone.slnx")))
            dir = dir.Parent;
        dir.Should().NotBeNull();

        string jarPath = Path.Combine(dir!.FullName, "tools", "scrcpy-server.jar");
        File.Exists(jarPath).Should().BeTrue("patched scrcpy-server.jar must exist under tools/");

        using var zip = ZipFile.OpenRead(jarPath);
        var dexEntry = zip.GetEntry("classes.dex");
        dexEntry.Should().NotBeNull();

        using var ms = new MemoryStream();
        using (var s = dexEntry!.Open()) s.CopyTo(ms);
        byte[] dex = ms.ToArray();

        uint headerAdler = BinaryPrimitives.ReadUInt32LittleEndian(dex.AsSpan(8, 4));
        headerAdler.Should().Be(ComputeAdler32(dex.AsSpan(12)));

        byte[] actualSha1 = SHA1.HashData(dex.AsSpan(32));
        dex.AsSpan(12, 20).ToArray().Should().Equal(actualSha1);

        // Verify UhidManager.buildUhidCreate2Req emits const/16 v5, 0x0018 (BUS_I2C) at 0x4d702
        dex.AsSpan(0x4d702, 4).ToArray().Should().Equal([0x13, 0x05, 0x18, 0x00]);
    }

    [Fact]
    public void RootTProxyBootstrapper_UsesKernelDummy0_AndCleansLegacyBp0WithoutTouchingIptables()
    {
        RootTProxyBootstrapper.HealthProbeCommand.Should().Contain("! ip link show bp0");
        RootTProxyBootstrapper.HealthProbeCommand.Should().Contain("ip addr show dummy0");
        RootTProxyBootstrapper.LegacyInterfaceCleanupCommand.Should().Contain("ip link del bp0");
        RootTProxyBootstrapper.LegacyInterfaceCleanupCommand.Should().NotContain("BP_NAT_OUT");
        RootTProxyBootstrapper.LegacyInterfaceCleanupCommand.Should().NotContain("BP_FLT_OUT");
    }

    private static uint ComputeAdler32(ReadOnlySpan<byte> data)
    {
        const uint mod = 65521;
        uint s1 = 1, s2 = 0;
        foreach (byte b in data)
        {
            s1 = (s1 + b) % mod;
            s2 = (s2 + s1) % mod;
        }
        return (s2 << 16) | s1;
    }
}
