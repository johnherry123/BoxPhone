// ===========================================================================
// BoxPhone.Tests.Server — AlertDispatcher Tests
// ===========================================================================
using BoxPhone.Server.Hubs;
using BoxPhone.Server.Services;
using Microsoft.AspNetCore.SignalR;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Server;

public sealed class AlertDispatcherTests
{
    // -----------------------------------------------------------------------
    // DispatchAsync — sends alert via IHubContext
    // -----------------------------------------------------------------------

    [Fact]
    public async Task DispatchAsync_CallsSendAsync_OnAllClients()
    {
        // Arrange
        var mockHub     = Substitute.For<IHubContext<DeviceHub>>();
        var mockClients = Substitute.For<IHubClients>();
        var mockProxy   = Substitute.For<IClientProxy>();

        mockHub.Clients.Returns(mockClients);
        mockClients.All.Returns(mockProxy);

        var log        = TestLoggerFactory.Create<AlertDispatcher>();
        var dispatcher = new AlertDispatcher(mockHub, log);

        var alert = new DeviceAlert(
            DeviceSerial: "SN-001",
            Type: AlertType.CaptchaDetected,
            Detail: "Captcha found on screen",
            FrameSnapshot: null,
            TimestampUtc: DateTime.UtcNow
        );

        // Act
        await dispatcher.DispatchAsync(alert);

        // Assert: SendCoreAsync called once on All clients with correct method name
        await mockProxy.Received(1).SendCoreAsync(
            DeviceHub.ClientMethods.OnAlert,
            Arg.Is<object?[]>(args => args.Length == 1 && args[0] is DeviceAlert),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task DispatchAsync_IpRotationFailed_Alert_IsDispatched()
    {
        var mockHub     = Substitute.For<IHubContext<DeviceHub>>();
        var mockClients = Substitute.For<IHubClients>();
        var mockProxy   = Substitute.For<IClientProxy>();
        mockHub.Clients.Returns(mockClients);
        mockClients.All.Returns(mockProxy);

        var log        = TestLoggerFactory.Create<AlertDispatcher>();
        var dispatcher = new AlertDispatcher(mockHub, log);

        var alert = new DeviceAlert("SN-002", AlertType.IpRotationFailed, "Datacenter ASN", null, DateTime.UtcNow);
        await dispatcher.DispatchAsync(alert);

        await mockProxy.Received(1).SendCoreAsync(
            DeviceHub.ClientMethods.OnAlert,
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task DispatchAsync_MultipleAlerts_EachSent()
    {
        var mockHub     = Substitute.For<IHubContext<DeviceHub>>();
        var mockClients = Substitute.For<IHubClients>();
        var mockProxy   = Substitute.For<IClientProxy>();
        mockHub.Clients.Returns(mockClients);
        mockClients.All.Returns(mockProxy);

        var log        = TestLoggerFactory.Create<AlertDispatcher>();
        var dispatcher = new AlertDispatcher(mockHub, log);

        for (int i = 0; i < 5; i++)
        {
            await dispatcher.DispatchAsync(new DeviceAlert(
                $"SN-{i:D3}", AlertType.CaptchaDetected, $"Alert {i}", null, DateTime.UtcNow));
        }

        await mockProxy.Received(5).SendCoreAsync(
            DeviceHub.ClientMethods.OnAlert,
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>()
        );
    }
}
