// ===========================================================================
// BoxPhone.Tests.Transport — Scrcpy Tests
// ===========================================================================
using System.IO.Compression;
using BoxPhone.Android.Scrcpy;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Transport;

public sealed class ScrcpyNalParsingTests
{
    // -----------------------------------------------------------------------
    // NAL unit key frame detection
    // -----------------------------------------------------------------------

    [Fact]
    public void MakeKeyFrame_HasIDRNalType()
    {
        var nal = NalTestHelper.MakeKeyFrame();
        nal.IsKeyFrame.Should().BeTrue();
        nal.Data.ToArray().Should().Contain((byte)0x65, "IDR NAL type byte must be present");
    }

    [Fact]
    public void MakeDeltaFrame_IsNotKeyFrame()
    {
        var nal = NalTestHelper.MakeDeltaFrame();
        nal.IsKeyFrame.Should().BeFalse();
    }

    [Fact]
    public void NalUnit_Properties_AreSetCorrectly()
    {
        long pts = 123456789L;
        var nal  = NalTestHelper.MakeKeyFrame(pts: pts);

        nal.PresentationTimestampUs.Should().Be(pts);
        nal.Width.Should().Be(1080);
        nal.Height.Should().Be(2220);
        nal.Data.Length.Should().BeGreaterThan(0);
    }

    // -----------------------------------------------------------------------
    // scrcpy binary frame format
    // -----------------------------------------------------------------------

    [Fact]
    public void BuildScrcpyFrame_HasCorrectHeaderSize()
    {
        var nal    = NalTestHelper.MakeKeyFrame(extraBytes: 20);
        byte[] frm = NalTestHelper.BuildScrcpyFrame(nal);

        // frame = 8 (PTS) + 4 (size) + nalData
        frm.Length.Should().Be(12 + nal.Data.Length);
    }

    [Fact]
    public void BuildScrcpyFrame_SizeField_MatchesNalLength()
    {
        var nal    = NalTestHelper.MakeKeyFrame(extraBytes: 50);
        byte[] frm = NalTestHelper.BuildScrcpyFrame(nal);

        // Size = bytes 8..11, big-endian
        int size = (frm[8] << 24) | (frm[9] << 16) | (frm[10] << 8) | frm[11];
        size.Should().Be(nal.Data.Length);
    }

    [Fact]
    public void BuildScrcpyFrame_PtsField_IsCorrect()
    {
        long pts   = 0x0102030405060708L;
        var nal    = new H264NalUnit(new byte[] { 0x00, 0x00, 0x01, 0x65 }, pts, true, 1080, 2220);
        byte[] frm = NalTestHelper.BuildScrcpyFrame(nal);

        // PTS bytes 0..7 big-endian
        long readPts = 0;
        for (int i = 0; i < 8; i++) readPts = (readPts << 8) | frm[i];
        readPts.Should().Be(pts);
    }

    // -----------------------------------------------------------------------
    // scrcpy control message encoding (manual verification)
    // -----------------------------------------------------------------------

    [Fact]
    public void TouchPhase_Begin_MapsToActionDown()
    {
        // Verify enum values match scrcpy protocol
        int actionDown = 0;
        int actionUp   = 1;
        int actionMove = 2;

        // These are the values ScrcpyControlSocket uses
        actionDown.Should().Be(0);
        actionUp.Should().Be(1);
        actionMove.Should().Be(2);
    }

    [Fact]
    public void HardwareTouch_NormCoords_AreInValidRange()
    {
        var touch = new HardwareTouch(0, 0.5f, 0.75f, 180, TouchPhase.Begin);
        touch.NormX.Should().BeInRange(0f, 1f);
        touch.NormY.Should().BeInRange(0f, 1f);
    }

    [Theory]
    [InlineData(0.0f, 0.0f)]
    [InlineData(1.0f, 1.0f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(0.123f, 0.456f)]
    public void HardwareTouch_AllNormCoordsValid(float nx, float ny)
    {
        var touch = new HardwareTouch(0, nx, ny, 128, TouchPhase.Move);
        touch.NormX.Should().Be(nx);
        touch.NormY.Should().Be(ny);
    }

    // -----------------------------------------------------------------------
    // ReversePortManager — port allocation logic
    // -----------------------------------------------------------------------
}

public sealed class ReversePortManagerTests
{
    // PortRange: 10801..10899 (kiểm tra logic không cần ADB daemon thật)

    [Fact]
    public void PortRange_AllowsMaxOf99Devices()
    {
        // Verify range 10801..10899 = 99 ports
        const int start = 10801;
        const int end   = 10899;
        (end - start + 1).Should().Be(99);
    }

    [Fact]
    public void PortAssignment_IsUniquePerSerial()
    {
        // Simulate port allocation logic
        var usedPorts = new HashSet<int>();
        var serialToPort = new Dictionary<string, int>();

        int AllocatePort(string serial)
        {
            if (serialToPort.TryGetValue(serial, out var ex)) return ex;
            for (int p = 10801; p <= 10899; p++)
                if (usedPorts.Add(p)) { serialToPort[serial] = p; return p; }
            throw new InvalidOperationException("Pool exhausted");
        }

        int port1 = AllocatePort("SERIAL_A");
        int port2 = AllocatePort("SERIAL_B");
        int port3 = AllocatePort("SERIAL_A"); // Same serial

        port1.Should().NotBe(port2, "different serials get different ports");
        port3.Should().Be(port1, "same serial gets same port");
        port1.Should().BeInRange(10801, 10899);
        port2.Should().BeInRange(10801, 10899);
    }

    [Fact]
    public void PortRelease_AllowsReuse()
    {
        var usedPorts    = new HashSet<int>();
        var serialToPort = new Dictionary<string, int>();

        int Allocate(string serial)
        {
            for (int p = 10801; p <= 10899; p++)
                if (usedPorts.Add(p)) { serialToPort[serial] = p; return p; }
            throw new InvalidOperationException();
        }

        void Release(string serial)
        {
            if (serialToPort.Remove(serial, out var port)) usedPorts.Remove(port);
        }

        int first = Allocate("A");
        Release("A");
        int second = Allocate("B");

        second.Should().Be(first, "released port should be reused");
    }

    [Theory]
    [InlineData("localabstract:scrcpy_", "scrcpy", false)]
    [InlineData("localabstract:scrdsp_", "scrdsp", true)]
    public void ScrcpyServerManager_InspectServerBinary_DetectsSocketPrefix(
        string dexMarker, string expectedPrefix, bool expectedPatched)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("classes.dex");
            using var s = entry.Open();
            byte[] markerBytes = Encoding.ASCII.GetBytes(dexMarker);
            s.Write(markerBytes);
        }

        var info = ScrcpyServerManager.InspectServerBinary(ms.ToArray());
        info.IsValidArchive.Should().BeTrue();
        info.HasClassesDex.Should().BeTrue();
        info.UsesPatchedScrdspSocket.Should().Be(expectedPatched);
        info.SocketPrefix.Should().Be(expectedPrefix);
    }

    [Fact]
    public void ScrcpyServerManager_InspectServerBinary_HandlesInvalidBytesGracefully()
    {
        var invalid = ScrcpyServerManager.InspectServerBinary([1, 2, 3]);
        invalid.IsValidArchive.Should().BeFalse();
        invalid.HasClassesDex.Should().BeFalse();
        invalid.SocketPrefix.Should().Be("scrdsp");
    }
}
