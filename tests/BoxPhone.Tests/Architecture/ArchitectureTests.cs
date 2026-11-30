using System.Reflection;
using System.Xml.Linq;
using FluentAssertions;

namespace BoxPhone.Tests.Architecture;

/// <summary>
/// Guards the layering of the solution so projects cannot silently start depending on each other again.
///
///   Server ─► Application ─► { Runtime, Android, Networking, Vision, Infrastructure } ─► Shared
///
/// Lower layers never reference a higher layer, never reference each other sideways and never
/// reference ASP.NET (the web host is the only project allowed to know about HTTP/SignalR).
/// </summary>
public sealed class ArchitectureTests
{
    private static readonly IReadOnlyDictionary<string, string[]> AllowedProjectReferences =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["BoxPhone.Shared"]         = [],
            ["BoxPhone.Android"]        = ["BoxPhone.Shared"],
            ["BoxPhone.Networking"]     = ["BoxPhone.Shared"],
            ["BoxPhone.Vision"]         = ["BoxPhone.Shared"],
            ["BoxPhone.Runtime"]        = ["BoxPhone.Shared"],
            ["BoxPhone.Infrastructure"] = ["BoxPhone.Shared"],
            ["BoxPhone.Application"]    =
            [
                "BoxPhone.Shared", "BoxPhone.Android", "BoxPhone.Networking",
                "BoxPhone.Runtime", "BoxPhone.Vision", "BoxPhone.Infrastructure"
            ],
            ["BoxPhone.Server"]         =
            [
                "BoxPhone.Shared", "BoxPhone.Android", "BoxPhone.Networking", "BoxPhone.Runtime",
                "BoxPhone.Vision", "BoxPhone.Infrastructure", "BoxPhone.Application"
            ],
        };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BoxPhone.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("BoxPhone.slnx not found above " + AppContext.BaseDirectory);
    }

    public static IEnumerable<object[]> Projects() => AllowedProjectReferences.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Projects))]
    public void Project_OnlyReferencesAllowedLowerLayers(string project)
    {
        string csproj = Path.Combine(RepoRoot(), "src", project, project + ".csproj");
        File.Exists(csproj).Should().BeTrue($"{csproj} must exist");

        var references = XDocument.Load(csproj)
            .Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/')))
            .ToList();

        references.Where(r => !AllowedProjectReferences[project].Contains(r)).Should().BeEmpty(
            $"{project} may only depend on: {string.Join(", ", AllowedProjectReferences[project])}");
    }

    [Fact]
    public void EverySourceProject_IsCoveredByTheLayerRules()
    {
        var onDisk = Directory.GetDirectories(Path.Combine(RepoRoot(), "src"))
            .Select(Path.GetFileName)
            .ToList();

        onDisk.Should().BeEquivalentTo(AllowedProjectReferences.Keys,
            "a new project under src/ must be added to the layer rules above");
    }

    [Theory]
    [InlineData(typeof(BoxPhone.Shared.Models.DeviceDescriptor))]
    [InlineData(typeof(BoxPhone.Android.Adb.AdbSmartSocketClient))]
    [InlineData(typeof(BoxPhone.Networking.KillSwitch.HardKillSwitch))]
    [InlineData(typeof(BoxPhone.Runtime.Actors.DeviceActor))]
    [InlineData(typeof(BoxPhone.Vision.H264FrameDecoder))]
    [InlineData(typeof(BoxPhone.Infrastructure.Persistence.BoxPhoneDbContext))]
    [InlineData(typeof(BoxPhone.Application.Orders.OrderCaptureCoordinator))]
    public void NonWebLayers_DoNotReferenceAspNetCore(Type anchor)
    {
        var referenced = anchor.Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(n => n.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
            .ToList();

        referenced.Should().BeEmpty($"{anchor.Assembly.GetName().Name} must stay free of ASP.NET");
    }

    [Theory]
    [InlineData(typeof(BoxPhone.Shared.Models.DeviceDescriptor), new[] { "BoxPhone.Android", "BoxPhone.Networking", "BoxPhone.Runtime", "BoxPhone.Vision", "BoxPhone.Infrastructure", "BoxPhone.Application", "BoxPhone.Server" })]
    [InlineData(typeof(BoxPhone.Runtime.Actors.DeviceActor), new[] { "BoxPhone.Android", "BoxPhone.Networking", "BoxPhone.Vision", "BoxPhone.Infrastructure", "BoxPhone.Application", "BoxPhone.Server" })]
    [InlineData(typeof(BoxPhone.Android.Adb.AdbSmartSocketClient), new[] { "BoxPhone.Networking", "BoxPhone.Runtime", "BoxPhone.Vision", "BoxPhone.Infrastructure", "BoxPhone.Application", "BoxPhone.Server" })]
    [InlineData(typeof(BoxPhone.Networking.KillSwitch.HardKillSwitch), new[] { "BoxPhone.Android", "BoxPhone.Runtime", "BoxPhone.Vision", "BoxPhone.Infrastructure", "BoxPhone.Application", "BoxPhone.Server" })]
    public void LowerLayers_DoNotReferenceForbiddenAssemblies(Type anchor, string[] forbidden)
    {
        var referenced = anchor.Assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();
        referenced.Should().NotContain(forbidden);
    }
}
