// ===========================================================================
// BoxPhone.RuntimeHarness — Integration smoke test for Phase 4
//
// Steps exercised (without real hardware — all paths go through stubs):
//   1. HumanizerEngine: Gaussian touch point sampling + Bezier swipe generation
//   2. HumanizerEngine: LogNormal hold duration + Gamma think time
//   3. YoloOnnxVisionEngine: stub-mode initialization (no ONNX file needed)
//   4. H264FrameDecoder: start + graceful shutdown (stub mode without FFmpeg DLLs)
//   5. DeviceActor: 6-param constructor + PostAsync + GetSnapshot
//   6. DeviceActor: 7-param constructor (with IpAuditorService) + IP rotation
//   7. DeviceActorSupervisor: Register, GetAllSnapshots, Dispose
// ===========================================================================
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Humanizer;
using BoxPhone.Runtime.Vision;
using BoxPhone.Networking.IpVerification;
using BoxPhone.Shared.Abstractions;
using BoxPhone.Shared.Models;
using Microsoft.Extensions.Logging;
using System.Drawing;
using System.Net.Sockets;
using System.Threading.Channels;

// ── Logging setup ────────────────────────────────────────────────────────────
using ILoggerFactory logFact = LoggerFactory.Create(b =>
    b.AddConsole().SetMinimumLevel(LogLevel.Debug));

var log = logFact.CreateLogger<Program>();
log.LogInformation("=== BoxPhone RuntimeHarness Phase 4 — Integration Smoke Test ===");

// ── 1. HumanizerEngine ───────────────────────────────────────────────────────
{
    log.LogInformation("[Step 1] HumanizerEngine — Gaussian touch sampling");
    var humanizer = new HumanizerEngine();

    var bbox = new RectangleF(0.4f, 0.45f, 0.2f, 0.1f);
    for (int i = 0; i < 5; i++)
    {
        var pt = humanizer.SampleTouchPoint(bbox, slotId: 0);
        log.LogInformation("  Touch #{I}: NormX={X:F4}, NormY={Y:F4}", i, pt.NormX, pt.NormY);

        bool inBbox = pt.NormX >= bbox.Left && pt.NormX <= bbox.Right
                   && pt.NormY >= bbox.Top  && pt.NormY <= bbox.Bottom;
        if (!inBbox)
        {
            log.LogError("  FAIL: touch point outside bbox!");
            Environment.Exit(1);
        }
    }
    log.LogInformation("  → Gaussian touch OK");

    // Bezier swipe — SampleSwipeSequence returns IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)>
    var swipe = humanizer.SampleSwipeSequence(
        new PointF(0.5f, 0.8f), new PointF(0.5f, 0.2f),
        SwipeProfile.Default);

    log.LogInformation("  Swipe: {N} steps, first=({X0:F4},{Y0:F4}), last=({XN:F4},{YN:F4})",
        swipe.Count,
        swipe[0].Touch.NormX, swipe[0].Touch.NormY,
        swipe[^1].Touch.NormX, swipe[^1].Touch.NormY);

    if (swipe.Count < 5)
    {
        log.LogError("  FAIL: swipe too few steps");
        Environment.Exit(1);
    }
    log.LogInformation("  → Bezier swipe OK");
}

// ── 2. Hold duration + Think time ───────────────────────────────────────────
{
    log.LogInformation("[Step 2] HumanizerEngine — LogNormal + Gamma distributions");
    var humanizer = new HumanizerEngine();

    // SampleHoldDuration returns TimeSpan
    TimeSpan holdTs = humanizer.SampleHoldDuration();
    int holdMs = (int)holdTs.TotalMilliseconds;
    log.LogInformation("  Hold duration: {Ms}ms (expect 48–118ms)", holdMs);
    if (holdMs < 30 || holdMs > 200)
    {
        log.LogError("  FAIL: hold duration out of expected range");
        Environment.Exit(1);
    }

    // SampleThinkTimeMs returns TimeSpan too
    TimeSpan thinkTs = humanizer.SampleThinkTimeMs(WorkflowActionType.TapButton);
    log.LogInformation("  Think time (TapButton): {Ms}ms", (int)thinkTs.TotalMilliseconds);
    if (thinkTs.TotalMilliseconds < 50)
    {
        log.LogError("  FAIL: think time suspiciously low");
        Environment.Exit(1);
    }
    log.LogInformation("  → Distributions OK");
}

// ── 3. YoloOnnxVisionEngine stub mode ───────────────────────────────────────
{
    log.LogInformation("[Step 3] YoloOnnxVisionEngine — stub mode (no ONNX file)");
    var visionLog = logFact.CreateLogger<YoloOnnxVisionEngine>();
    var engine    = new YoloOnnxVisionEngine(visionLog, "models/nonexistent.onnx");
    await engine.InitializeAsync();

    var fakeNal = new H264NalUnit(
        Data: ReadOnlyMemory<byte>.Empty,
        PresentationTimestampUs: 0,
        IsKeyFrame: false,
        Width: 0,
        Height: 0);

    var dets = await engine.DetectAsync(fakeNal, [], CancellationToken.None);
    log.LogInformation("  DetectAsync (stub): {N} detections", dets.Count);
    if (dets.Count != 0)
    {
        log.LogError("  FAIL: stub mode should return 0 detections");
        Environment.Exit(1);
    }

    bool isCaptcha = engine.IsCaptchaFrame(fakeNal);
    log.LogInformation("  IsCaptchaFrame (stub): {V}", isCaptcha);
    await engine.DisposeAsync();
    log.LogInformation("  → YoloOnnxVisionEngine stub OK");
}

// ── 4. H264FrameDecoder stub mode ────────────────────────────────────────────
{
    log.LogInformation("[Step 4] H264FrameDecoder — stub mode (no FFmpeg DLLs required)");
    var decoderLog = logFact.CreateLogger<H264FrameDecoder>();
    var channel    = Channel.CreateUnbounded<H264NalUnit>();
    var decoder    = new H264FrameDecoder(decoderLog, channel, "HARNESS-TEST")
    {
        VisionFps    = 8,
        TargetWidth  = 720,
        TargetHeight = 1280
    };

    using var cts = new CancellationTokenSource();
    decoder.Start(cts.Token);
    await Task.Delay(200); // Let decode loop run briefly in stub mode

    var mat = decoder.GetLatestFrameMat(); // Should be null — no frames decoded
    log.LogInformation("  GetLatestFrameMat: {Result}",
        mat is null ? "null (OK — no frames)" : "non-null (unexpected)");

    await decoder.DisposeAsync();
    log.LogInformation("  Decoded frames: {N}", decoder.DecodedFrameCount);
    log.LogInformation("  → H264FrameDecoder lifecycle OK");
}

// ── 5. DeviceActor (6-param constructor) ────────────────────────────────────
{
    log.LogInformation("[Step 5] DeviceActor — 6-param constructor + message dispatch");
    var descriptor = new DeviceDescriptor("TEST001", "SM-N960F", "Samsung",
                                          1080, 2220, 10801);

    var actorLog = logFact.CreateLogger<DeviceActor>();

    await using var actor = new DeviceActor(actorLog, descriptor,
        new StubInputSink(), new StubVideoSource(),
        new StubProxy(), new StubKillSwitch());
    actor.Start();

    // Post a workflow start (requires WorkflowId + WorkflowJson)
    await actor.PostAsync(new ActorMessage.StartWorkflow("shopee-addtocart-v1", "{}"));
    await Task.Delay(150);

    var snap = actor.GetSnapshot();
    log.LogInformation("  Snapshot: Serial={S}, State={St}, Workflow={W}",
        snap.Serial, snap.State, snap.ActiveWorkflowId);

    if (snap.Serial != "TEST001")
    {
        log.LogError("  FAIL: serial mismatch");
        Environment.Exit(1);
    }
    log.LogInformation("  → DeviceActor 6-param OK");
}

// ── 6. DeviceActor (7-param with IpAuditorService) ──────────────────────────
{
    log.LogInformation("[Step 6] DeviceActor — IP rotation with IpAuditorService");
    var descriptor = new DeviceDescriptor("TEST002", "SM-N960F", "Samsung",
                                          1080, 2220, 10802);

    var auditorLog = logFact.CreateLogger<IpAuditorService>();
    var auditor    = new IpAuditorService(auditorLog);
    var actorLog   = logFact.CreateLogger<DeviceActor>();

    await using var actor = new DeviceActor(actorLog, descriptor,
        new StubInputSink(), new StubVideoSource(),
        new StubProxy(), new StubKillSwitch(), auditor);

    actor.Start();
    await actor.PostAsync(new ActorMessage.TriggerIpRotation());
    await Task.Delay(400);

    var snap = actor.GetSnapshot();
    log.LogInformation("  After IP rotation: State={St}", snap.State);
    log.LogInformation("  → DeviceActor 7-param IP rotation OK");
}

// ── 7. DeviceActorSupervisor ─────────────────────────────────────────────────
{
    log.LogInformation("[Step 7] DeviceActorSupervisor — register + snapshot + dispose");
    var supLog     = logFact.CreateLogger<DeviceActorSupervisor>();
    var supervisor = new DeviceActorSupervisor(supLog);

    var descriptor = new DeviceDescriptor("TEST003", "SM-N960F", "Samsung",
                                          1080, 2220, 10803);
    var actorLog   = logFact.CreateLogger<DeviceActor>();
    var actor      = new DeviceActor(actorLog, descriptor,
        new StubInputSink(), new StubVideoSource(),
        new StubProxy(), new StubKillSwitch());
    actor.Start();
    supervisor.Register(actor);

    var snaps = supervisor.GetAllSnapshots();
    log.LogInformation("  Supervisor snapshots: {N}", snaps.Count);
    if (snaps.Count != 1)
    {
        log.LogError("  FAIL: expected 1 snapshot");
        Environment.Exit(1);
    }

    await supervisor.UnregisterAsync("TEST003");
    await supervisor.DisposeAsync();
    log.LogInformation("  → DeviceActorSupervisor OK");
}

log.LogInformation("=== All Phase 4 integration smoke tests PASSED ===");

// =============================================================================
// Stub implementations for harness (no real hardware required)
// =============================================================================

sealed class StubInputSink : IHardwareInputSink
{
    public ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default)
        => ValueTask.CompletedTask;
    public ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}

sealed class StubVideoSource : IVideoFrameSource
{
    private readonly Channel<H264NalUnit> _ch = Channel.CreateUnbounded<H264NalUnit>();
    public ChannelReader<H264NalUnit> NalUnits => _ch.Reader;
    public ValueTask StartAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask StopAsync(CancellationToken ct = default)  => ValueTask.CompletedTask;
}

sealed class StubProxy : IUpstreamProxy
{
    public ProxyType Type          => ProxyType.ExternalSocks5;
    public string    LocalBindIp   => "127.0.0.1";
    public int       LocalBindPort => 0;

    public ValueTask<Socket> ConnectUpstreamAsync(
        string targetHost, int targetPort, CancellationToken ct)
        => throw new NotSupportedException("Stub proxy does not open real connections.");

    public ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
        => ValueTask.FromResult(new IpRotationResult(
            Success:               true,
            NewIp:                 "1.2.3.4",
            OldIp:                 "0.0.0.0",
            Asn:                   "AS12345",
            Isp:                   "StubISP",
            IsMobileOrResidential: true,
            LatencyMs:             50,
            TimezoneId:            "Asia/Ho_Chi_Minh"));

    public ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
        => ValueTask.FromResult("1.2.3.4");
}

sealed class StubKillSwitch : IKillSwitch
{
    public KillSwitchState State => KillSwitchState.Released;
    public void Engage(string deviceSerial, KillReason reason) { }
    public void Release(string deviceSerial) { }
    public void Register(string deviceSerial, Socket socket) { }
    public void Unregister(string deviceSerial, Socket socket) { }
}
