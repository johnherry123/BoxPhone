// ===========================================================================
// BoxPhone.Tests.Phase7 — SessionRotationOrderTests
//
// Verifies the safety invariant of IP-rotation sequencing inside DeviceActor:
//   1. KillSwitch.Engage() BEFORE proxy.RotateIpAsync()
//   2. KillSwitch.Release() NEVER called when IP audit fails (same IP returned)
//
// Uses NSubstitute call-order interception via a shared log list.
// Class name SessionRotationOrderTests is distinct from existing
// DeviceLifecycleStateMachineTests (Runtime/StateMachineTests.cs).
// ===========================================================================
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Phase7;

/// <summary>
/// Deterministic call-sequence ordering tests for the IP rotation safety protocol.
/// </summary>
public sealed class SessionRotationOrderTests
{
    private static DeviceDescriptor MakeDescriptor(string serial = "STATE-MACHINE-001") =>
        new(serial, "SM-N960F", "Samsung", 1080, 2220, 10850);

    // -----------------------------------------------------------------------
    // Test 1 — KillSwitch engaged BEFORE proxy rotation
    // -----------------------------------------------------------------------
    [Fact]
    public async Task IpRotation_KillSwitchEngaged_BeforeProxyRotate()
    {
        const string serial = "STATE-ORDER-001";

        var callLog       = new List<string>();
        var rotatedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy         = Substitute.For<IUpstreamProxy>();
        var killSwitch    = Substitute.For<IKillSwitch>();
        var inputSink     = Substitute.For<IHardwareInputSink>();
        var videoSrc      = Substitute.For<IVideoFrameSource>();

        proxy.Type.Returns(ProxyType.ExternalSocks5);

        // Record call order ─────────────────────────────────────────────────
        killSwitch.When(k => k.Engage(Arg.Any<string>(), Arg.Any<KillReason>()))
                  .Do(_ => { lock (callLog) { callLog.Add("KillSwitch.Engage"); } });

        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
             .Returns(ci =>
             {
                 lock (callLog) { callLog.Add("Proxy.RotateIpAsync"); }
                 rotatedSignal.TrySetResult();
                 // Return a failed result so the actor does not proceed to Release
                 return ValueTask.FromResult(new IpRotationResult(
                     Success:               false,
                     NewIp:                 string.Empty,
                     OldIp:                 "1.2.3.4",
                     Asn:                   string.Empty,
                     Isp:                   string.Empty,
                     IsMobileOrResidential: false,
                     LatencyMs:             0,
                     TimezoneId:            string.Empty,
                     FailureReason:         "Simulated modem reset timeout"));
             });

        proxy.GetCurrentPublicIpAsync(Arg.Any<CancellationToken>())
             .Returns(ValueTask.FromResult("1.2.3.4"));

        // Kill-switch mock state: stays Active throughout
        killSwitch.State.Returns(KillSwitchState.Active);

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(serial),
            inputSink,
            videoSrc,
            proxy,
            killSwitch);   // No auditor → audit skipped; rotation still engages KS

        actor.Start();

        // Post TriggerIpRotation and deterministically wait until actor dispatches Proxy.RotateIpAsync
        await actor.PostAsync(new ActorMessage.TriggerIpRotation());
        await rotatedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // ── Ordering assertion ─────────────────────────────────────────────
        int ksIdx, rotIdx;
        string joined;
        lock (callLog)
        {
            ksIdx  = callLog.IndexOf("KillSwitch.Engage");
            rotIdx = callLog.IndexOf("Proxy.RotateIpAsync");
            joined = string.Join(", ", callLog);
        }

        ksIdx.Should().BeGreaterThanOrEqualTo(0,
            because: "KillSwitch.Engage must have been called during IP rotation");
        rotIdx.Should().BeGreaterThanOrEqualTo(0,
            because: "Proxy.RotateIpAsync must have been called during IP rotation");

        ksIdx.Should().BeLessThan(rotIdx,
            because: "SAFETY INVARIANT: KillSwitch must be Engaged BEFORE proxy rotation starts " +
                     $"(actual log: [{joined}])");
    }

    // -----------------------------------------------------------------------
    // Test 2 — KillSwitch NOT released after failed rotation (RotateIpAsync fails)
    // -----------------------------------------------------------------------
    [Fact]
    public async Task IpRotation_RotateFails_KillSwitchNeverReleased()
    {
        const string serial = "STATE-ORDER-002";

        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();

        proxy.Type.Returns(ProxyType.ExternalSocks5);
        killSwitch.State.Returns(KillSwitchState.Active);

        var rotatedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // RotateIpAsync returns failure immediately
        proxy.RotateIpAsync(Arg.Any<CancellationToken>())
             .Returns(_ =>
             {
                 rotatedSignal.TrySetResult();
                 return ValueTask.FromResult(new IpRotationResult(
                     Success:               false,
                     NewIp:                 string.Empty,
                     OldIp:                 "5.5.5.5",
                     Asn:                   string.Empty,
                     Isp:                   string.Empty,
                     IsMobileOrResidential: false,
                     LatencyMs:             0,
                     TimezoneId:            string.Empty,
                     FailureReason:         "Hilink modem HTTP timeout"));
             });

        proxy.GetCurrentPublicIpAsync(Arg.Any<CancellationToken>())
             .Returns(ValueTask.FromResult("5.5.5.5"));

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor(serial),
            inputSink,
            videoSrc,
            proxy,
            killSwitch);

        actor.Start();
        await actor.PostAsync(new ActorMessage.TriggerIpRotation());
        await rotatedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        // SAFETY: Release must NEVER be called when rotation fails
        killSwitch.DidNotReceive().Release(Arg.Any<string>());
    }

    // -----------------------------------------------------------------------
    // Test 3 — Stop workflow message does not throw when actor is idle
    // -----------------------------------------------------------------------
    [Fact]
    public async Task StopWorkflow_WhenIdle_CompletesWithoutException()
    {
        var proxy      = Substitute.For<IUpstreamProxy>();
        var killSwitch = Substitute.For<IKillSwitch>();
        var inputSink  = Substitute.For<IHardwareInputSink>();
        var videoSrc   = Substitute.For<IVideoFrameSource>();

        proxy.Type.Returns(ProxyType.ExternalSocks5);

        await using var actor = new DeviceActor(
            TestLoggerFactory.Create<DeviceActor>(),
            MakeDescriptor("STATE-ORDER-003"),
            inputSink, videoSrc, proxy, killSwitch);

        actor.Start();

        // Fire StopWorkflow when no workflow is running — must not fault the actor
        Func<Task> act = async () =>
        {
            await actor.PostAsync(new ActorMessage.StopWorkflow());
            await Task.Delay(300);
        };

        await act.Should().NotThrowAsync(
            because: "StopWorkflow on idle actor must be a no-op, not an exception");

        // Actor must still be in a valid (non-faulted) state
        actor.State.Should().NotBe(DeviceLifecycleState.Faulted,
            because: "idle actor receiving StopWorkflow must remain in a healthy state");
    }
}

