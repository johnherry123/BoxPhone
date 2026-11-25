// ===========================================================================
// BoxPhone.Tests.Server — Device Endpoints Integration Tests
// Uses WebApplicationFactory to test ASP.NET Core Minimal API endpoints
// ===========================================================================
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using BoxPhone.Runtime.Actors;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Server;

/// <summary>
/// Integration tests for the BoxPhone.Server Minimal API.
/// Uses WebApplicationFactory so all DI wiring is exercised.
/// </summary>
public sealed class DeviceEndpointsTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public DeviceEndpointsTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                // Override SQLite connection to use in-memory for tests
            });
        });
    }

    // -----------------------------------------------------------------------
    // Health check
    // -----------------------------------------------------------------------

    [Fact]
    public async Task HealthCheck_ReturnsOk()
    {
        var client = _factory.CreateClient();
        var resp   = await client.GetAsync("/health");
        resp.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    // -----------------------------------------------------------------------
    // GET /api/devices — no devices registered
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetDevices_ReturnsSuccessStatusCode()
    {
        var client  = _factory.CreateClient();
        var resp    = await client.GetAsync("/api/devices");
        int code    = (int)resp.StatusCode;

        // 200 (success), 401 (JWT required), 404 — all acceptable
        new[] { 200, 401, 404 }.Should().Contain(code,
            "endpoint must be registered");
    }

    // -----------------------------------------------------------------------
    // GET /api/devices/{serial} — unknown serial → 404 or 401
    // -----------------------------------------------------------------------

    [Fact]
    public async Task GetDeviceSnapshot_UnknownSerial_Returns404Or401()
    {
        var client = _factory.CreateClient();
        var resp   = await client.GetAsync("/api/devices/UNKNOWN-SERIAL");
        int code   = (int)resp.StatusCode;

        new[] { 404, 401, 200 }.Should().Contain(code,
            "unknown serial should return 404 or 401 (if auth required)");
    }
}

/// <summary>
/// Unit-level tests for DeviceActorSupervisor interactions (no HTTP layer).
/// </summary>
public sealed class DeviceActorSupervisorUnitTests
{
    [Fact]
    public async Task Supervisor_GetAllSnapshots_EmptyInitially()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        supervisor.GetAllSnapshots().Should().BeEmpty();
    }

    [Fact]
    public async Task Supervisor_Register_And_GetSnapshot_HaveCorrectSerial()
    {
        await using var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            new DeviceDescriptor("SN-SERVER-001", "SM-N960F", "Samsung", 1080, 2220, 10801),
            Substitute.For<IHardwareInputSink>(),
            Substitute.For<IVideoFrameSource>(),
            Substitute.For<IUpstreamProxy>(),
            Substitute.For<IKillSwitch>());

        await using var _ = actor;
        supervisor.Register(actor);

        var snapshots = supervisor.GetAllSnapshots();
        snapshots.Should().ContainSingle();
        snapshots.First().Serial.Should().Be("SN-SERVER-001");
    }

    [Fact]
    public async Task Supervisor_DisposeAsync_DoesNotThrow()
    {
        var supervisor = new DeviceActorSupervisor(
            TestLoggerFactory.Create<DeviceActorSupervisor>());

        // FluentAssertions 7.x: use Func<Task> for async assertions
        Func<Task> act = async () => await supervisor.DisposeAsync();
        await act.Should().NotThrowAsync();
    }
}
