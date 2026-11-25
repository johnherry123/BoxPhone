// ===========================================================================
// BoxPhone.Tests.Server — VideoFrameRegistry Tests
// ===========================================================================
using BoxPhone.Server.Services;

namespace BoxPhone.Tests.Server;

public sealed class VideoFrameRegistryTests
{
    // Note: VideoFrameRegistry is static — tests must use unique serials to avoid cross-test contamination.

    [Fact]
    public void Register_And_TryGet_ReturnsRegisteredReader()
    {
        string serial = $"VFR-{Guid.NewGuid():N}";
        var channel = Channel.CreateUnbounded<H264NalUnit>();
        VideoFrameRegistry.Register(serial, channel.Reader);

        bool found = VideoFrameRegistry.TryGet(serial, out var reader);

        found.Should().BeTrue();
        reader.Should().BeSameAs(channel.Reader);

        VideoFrameRegistry.Unregister(serial);
    }

    [Fact]
    public void TryGet_UnknownSerial_ReturnsFalse()
    {
        bool found = VideoFrameRegistry.TryGet($"GHOST-{Guid.NewGuid():N}", out var reader);

        found.Should().BeFalse();
        reader.Should().BeNull();
    }

    [Fact]
    public void Unregister_RemovesEntry()
    {
        string serial = $"VFR-UNREG-{Guid.NewGuid():N}";
        var channel = Channel.CreateUnbounded<H264NalUnit>();
        VideoFrameRegistry.Register(serial, channel.Reader);

        VideoFrameRegistry.Unregister(serial);

        VideoFrameRegistry.TryGet(serial, out _).Should().BeFalse();
    }

    [Fact]
    public void Register_Overwrite_ReplacesOldReader()
    {
        string serial = $"VFR-OVR-{Guid.NewGuid():N}";
        var ch1 = Channel.CreateUnbounded<H264NalUnit>();
        var ch2 = Channel.CreateUnbounded<H264NalUnit>();

        VideoFrameRegistry.Register(serial, ch1.Reader);
        VideoFrameRegistry.Register(serial, ch2.Reader); // overwrite

        VideoFrameRegistry.TryGet(serial, out var reader);
        reader.Should().BeSameAs(ch2.Reader, "second registration should replace first");

        VideoFrameRegistry.Unregister(serial);
    }

    [Fact]
    public void MultipleSerials_AreIndependentlyTracked()
    {
        string s1 = $"VFR-A-{Guid.NewGuid():N}";
        string s2 = $"VFR-B-{Guid.NewGuid():N}";
        var ch1 = Channel.CreateUnbounded<H264NalUnit>();
        var ch2 = Channel.CreateUnbounded<H264NalUnit>();

        VideoFrameRegistry.Register(s1, ch1.Reader);
        VideoFrameRegistry.Register(s2, ch2.Reader);

        VideoFrameRegistry.TryGet(s1, out var r1);
        VideoFrameRegistry.TryGet(s2, out var r2);

        r1.Should().BeSameAs(ch1.Reader);
        r2.Should().BeSameAs(ch2.Reader);
        r1.Should().NotBeSameAs(r2);

        VideoFrameRegistry.Unregister(s1);
        VideoFrameRegistry.Unregister(s2);
    }

    [Fact]
    public void Unregister_NonExistent_DoesNotThrow()
    {
        Action act = () => VideoFrameRegistry.Unregister($"NEVER-REG-{Guid.NewGuid():N}");
        act.Should().NotThrow();
    }
}

