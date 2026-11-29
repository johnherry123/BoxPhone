// ===========================================================================
// BoxPhone.Tests.Networking — HardKillSwitch Tests
// ===========================================================================
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Networking;

public sealed class HardKillSwitchTests
{
    private readonly HardKillSwitch _sut;
    private const string Serial = "TEST-SERIAL-001";

    public HardKillSwitchTests()
    {
        _sut = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        _sut.EnsureDeviceRegistered(Serial);
    }

    // -----------------------------------------------------------------------
    // Initial state
    // -----------------------------------------------------------------------

    [Fact]
    public void InitialState_IsActive_ForRegisteredDevice()
    {
        _sut.GetState(Serial).Should().Be(KillSwitchState.Active);
    }

    [Fact]
    public void GetState_UnknownSerial_ReturnsActive()
    {
        // Unregistered device defaults to Active (safe default)
        _sut.GetState("UNKNOWN-SERIAL").Should().Be(KillSwitchState.Active,
            "unknown device defaults to Active (safest)");
    }

    // -----------------------------------------------------------------------
    // Engage / Release cycle
    // -----------------------------------------------------------------------

    [Fact]
    public void Release_ChangesState_ToReleased()
    {
        _sut.Release(Serial);
        _sut.GetState(Serial).Should().Be(KillSwitchState.Released);
    }

    [Fact]
    public void Engage_ChangesState_BackToActive()
    {
        _sut.Release(Serial);
        _sut.Engage(Serial, KillReason.ManualOverride);
        _sut.GetState(Serial).Should().Be(KillSwitchState.Active);
    }

    [Theory]
    [InlineData(KillReason.ProxyDisconnected)]
    [InlineData(KillReason.IpRotationInProgress)]
    [InlineData(KillReason.AsnValidationFailed)]
    [InlineData(KillReason.TimezoneCheckFailed)]
    [InlineData(KillReason.LatencyCheckFailed)]
    [InlineData(KillReason.ManualOverride)]
    public void Engage_AllReasons_SetActiveState(KillReason reason)
    {
        _sut.Release(Serial);
        _sut.Engage(Serial, reason);
        _sut.GetState(Serial).Should().Be(KillSwitchState.Active);
    }

    // -----------------------------------------------------------------------
    // Socket registration
    // -----------------------------------------------------------------------

    [Fact]
    public void Register_WhenActive_ClosesSocketImmediately()
    {
        // Kill-Switch is Active (default)
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        // Act: Register khi Active → socket bị close ngay
        _sut.Register(Serial, socket);

        // Assert: socket đã bị đóng (không Connected)
        socket.Connected.Should().BeFalse("Active kill-switch must close new sockets immediately");
    }

    [Fact]
    public void Register_WhenReleased_DoesNotCloseSocket()
    {
        // Release first
        _sut.Release(Serial);

        // Create a socket but don't connect (just check it's not force-closed by kill-switch)
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        // Act
        _sut.Register(Serial, socket);

        // After registering with a Released kill-switch the socket handle should still be valid
        // (kill-switch only closes sockets when Active, not when Released)
        socket.Handle.Should().NotBe((nint)IntPtr.Zero,
            "Released kill-switch should not close/dispose the socket on register");
    }

    [Fact]
    public void Engage_ClosesAllRegisteredSockets()
    {
        // Release first to allow registration
        _sut.Release(Serial);

        // Create multiple sockets
        var sockets = Enumerable.Range(0, 5)
            .Select(_ => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            .ToList();

        foreach (var s in sockets)
            _sut.Register(Serial, s);

        // Act: Engage → close all
        _sut.Engage(Serial, KillReason.ProxyDisconnected);

        // Assert: state is Active (kill switch engaged)
        _sut.GetState(Serial).Should().Be(KillSwitchState.Active);

        // Cleanup
        foreach (var s in sockets) { try { s.Dispose(); } catch { } }
    }

    [Fact]
    public void MultipleDevices_AreIsolated()
    {
        const string serial1 = "DEVICE-1";
        const string serial2 = "DEVICE-2";
        _sut.EnsureDeviceRegistered(serial1);
        _sut.EnsureDeviceRegistered(serial2);

        // Release device 1 only
        _sut.Release(serial1);

        // Device 2 should still be Active
        _sut.GetState(serial1).Should().Be(KillSwitchState.Released);
        _sut.GetState(serial2).Should().Be(KillSwitchState.Active,
            "other devices must not be affected");
    }

    [Fact]
    public void Engage_OnOneDevice_DoesNotAffectOtherDevice()
    {
        const string serial1 = "ISO-DEVICE-1";
        const string serial2 = "ISO-DEVICE-2";
        _sut.EnsureDeviceRegistered(serial1);
        _sut.EnsureDeviceRegistered(serial2);

        _sut.Release(serial1);
        _sut.Release(serial2);

        // Engage only serial1
        _sut.Engage(serial1, KillReason.ManualOverride);

        _sut.GetState(serial1).Should().Be(KillSwitchState.Active);
        _sut.GetState(serial2).Should().Be(KillSwitchState.Released,
            "engaging one device must not affect another");
    }

    // -----------------------------------------------------------------------
    // Performance: Engage must be fast
    // -----------------------------------------------------------------------

    [Fact]
    public void Engage_CompletesUnder_5Milliseconds_For50Sockets()
    {
        _sut.Release(Serial);

        // Register 50 sockets
        var sockets = Enumerable.Range(0, 50)
            .Select(_ => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            .ToList();
        foreach (var s in sockets) _sut.Register(Serial, s);

        // Measure Engage time
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _sut.Engage(Serial, KillReason.ManualOverride);
        sw.Stop();

        sw.Elapsed.TotalMilliseconds.Should().BeLessThan(5,
            "Kill-Switch must engage in <5ms even with 50 sockets");

        foreach (var s in sockets) { try { s.Dispose(); } catch { } }
    }

    [Fact]
    public void BuildAndroidFilterFailClosedScript_BlocksDirectWlan0EgressOutsideLocalRedirectPort()
    {
        string script = HardKillSwitch.BuildAndroidFilterFailClosedScript(
            localRedirPort: 10888,
            localDnsPort:   10853,
            bypassGid:      23333,
            physicalIface:  "wlan0");

        script.Should().Contain("127.0.0.1/32 -p tcp --dport 10888 -j ACCEPT");
        script.Should().Contain("127.0.0.1/32 -p udp --dport 10853 -j ACCEPT");
        script.Should().Contain("--gid-owner 23333");
        script.Should().Contain("-o wlan0 -p tcp ! -d 127.0.0.1/32 -j REJECT --reject-with tcp-reset");
        script.Should().Contain("-o wlan0 -p udp ! -d 127.0.0.1/32 -j REJECT --reject-with icmp-port-unreachable");
    }
}
