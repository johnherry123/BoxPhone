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

    [Fact]
    public async Task ScrcpyControlSocket_IgnoresNonFiniteTouchAndReleasesKeyOnCancel()
    {
        using var ms = new MemoryStream();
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
        // KeyDown wasn't sent if already canceled before write; test delay cancel specifically:
        using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(15));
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
}
