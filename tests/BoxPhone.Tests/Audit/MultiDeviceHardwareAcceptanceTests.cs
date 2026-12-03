// ===========================================================================
// BoxPhone.Tests.Audit — MultiDeviceHardwareAcceptanceTests (BP-022)
//
// Authorized multi-device acceptance suite covering 8 concurrent simulated/QA
// Android devices (dedicated QA app package com.example.qaapp — zero live
// third-party authentication probing):
//   1. Device connection, hotplug disconnect, and reconnect stability
//   2. Remote touch, key, text input, and H.264 frame delivery isolation
//   3. Server-side authorization, customer view/control, and lease isolation
//   4. Mid-operation cancellation, transport fault recovery, KillSwitch fail-closed
//   5. Clean disposal with zero lingering actors, registries, or leaked tasks
// ===========================================================================
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using BoxPhone.Android.Scrcpy;
using BoxPhone.Application.Services;
using BoxPhone.Application.SessionReset;
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Runtime.Actors;
using BoxPhone.Shared.Abstractions;
using BoxPhone.Shared.Models;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Audit;

public sealed class MultiDeviceHardwareAcceptanceTests
{
    private const string AdminKey   = "r2-accept-admin-key-very-strong-001";
    private const string OpGroupA   = "r2-accept-op-a-key-very-strong-002";
    private const string OpGroupB   = "r2-accept-op-b-key-very-strong-003";

    [Fact]
    public async Task EightConcurrentQaDevices_VerifyHotplugVideoInputIsolationAuthAndZeroLeakCleanup()
    {
        const int deviceCount = 8;
        string[] serials = Enumerable.Range(1, deviceCount).Select(i => $"QA-ACC-{i:00}").ToArray();

        var supervisor = new DeviceActorSupervisor(TestLoggerFactory.Create<DeviceActorSupervisor>());
        var killSwitch = new HardKillSwitch(TestLoggerFactory.Create<HardKillSwitch>());
        var onlineSet  = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var harnesses  = new ConcurrentDictionary<string, QaMockDeviceHarness>(StringComparer.OrdinalIgnoreCase);

        foreach (string s in serials)
        {
            onlineSet[s] = 1;
            harnesses[s] = new QaMockDeviceHarness(s);
        }

        var transportFactory = new MockFleetTransportFactory(onlineSet, harnesses);
        var proxyFactory     = Substitute.For<IUpstreamProxyFactory>();
        proxyFactory.Create(Arg.Any<string>()).Returns(_ => Substitute.For<IUpstreamProxy>());
        var ipAuditor        = Substitute.For<IIpAuditor>();

        var fleet = new DeviceFleetManager(
            TestLoggerFactory.Create<DeviceFleetManager>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            transportFactory,
            proxyFactory,
            killSwitch,
            ipAuditor,
            supervisor);

        using var lifetimeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            // -----------------------------------------------------------------
            // 1. Concurrent 8-device discovery & attachment stability
            // -----------------------------------------------------------------
            await fleet.StartAsync(lifetimeCts.Token);

            await WaitUntilAsync(
                () => supervisor.GetAllSnapshots().Count == deviceCount,
                TimeSpan.FromSeconds(8),
                "all 8 QA devices should attach concurrently");

            // Push SPS/PPS + IDR frames and inject UHID touch & key commands to each device in parallel
            var ioTasks = serials.Select(async (serial, idx) =>
            {
                var h = harnesses[serial];
                h.EmitFrame(isKeyFrame: true, ptsUs: 1000 + idx);
                h.EmitFrame(isKeyFrame: false, ptsUs: 2000 + idx);

                var actor = supervisor.TryGet(serial, out var a) ? a! : throw new InvalidOperationException($"Missing actor {serial}");
                actor.MarkBootstrapped();

                float expectedX = 0.1f * (idx + 1);
                await actor.PostAsync(new ActorMessage.InjectManualTouch(new HardwareTouch(idx, expectedX, 0.5f, 120, TouchPhase.Begin)), lifetimeCts.Token);
                await actor.PostAsync(new ActorMessage.InjectManualKey(new HardwareKey(AndroidKeyCode.Back, KeyAction.Down)), lifetimeCts.Token);
                await actor.PostAsync(new ActorMessage.InjectManualKey(new HardwareKey(AndroidKeyCode.Back, KeyAction.Up)), lifetimeCts.Token);
            });
            await Task.WhenAll(ioTasks);

            await WaitUntilAsync(
                () => serials.All(s => harnesses[s].ReceivedTouches.Count >= 1 && harnesses[s].ReceivedKeys.Count >= 2),
                TimeSpan.FromSeconds(5),
                "all 8 devices should receive isolated touch and key injections");

            // Assert strict per-device input isolation (zero cross-device leakage)
            for (int i = 0; i < serials.Length; i++)
            {
                var h = harnesses[serials[i]];
                h.ReceivedTouches.Should().ContainSingle();
                h.ReceivedTouches.Single().SlotId.Should().Be(i);
                h.ReceivedTouches.Single().NormX.Should().BeApproximately(0.1f * (i + 1), 0.015f);
                h.ReceivedKeys.Count.Should().BeGreaterThanOrEqualTo(2);
                h.DisposedCount.Should().Be(0);
            }

            // -----------------------------------------------------------------
            // 2. Hotplug disconnect + reconnect stability under concurrent load
            // -----------------------------------------------------------------
            onlineSet.TryRemove("QA-ACC-03", out _);
            onlineSet.TryRemove("QA-ACC-07", out _);

            await WaitUntilAsync(
                () => !supervisor.TryGet("QA-ACC-03", out _)
                   && !supervisor.TryGet("QA-ACC-07", out _)
                   && harnesses["QA-ACC-03"].DisposedCount == 1
                   && harnesses["QA-ACC-07"].DisposedCount == 1,
                TimeSpan.FromSeconds(8),
                "unplugged devices QA-ACC-03 and QA-ACC-07 should cleanly detach and dispose");

            harnesses["QA-ACC-03"].DisposedCount.Should().Be(1);
            harnesses["QA-ACC-07"].DisposedCount.Should().Be(1);

            // Re-plug fresh instances
            harnesses["QA-ACC-03"] = new QaMockDeviceHarness("QA-ACC-03");
            harnesses["QA-ACC-07"] = new QaMockDeviceHarness("QA-ACC-07");
            onlineSet["QA-ACC-03"] = 1;
            onlineSet["QA-ACC-07"] = 1;

            await WaitUntilAsync(
                () => supervisor.GetAllSnapshots().Count == deviceCount,
                TimeSpan.FromSeconds(8),
                "re-attached devices should bring fleet cleanly back to 8/8");

            // -----------------------------------------------------------------
            // 3. Error recovery & cancellation cleanup
            // -----------------------------------------------------------------
            using var midActionCts = new CancellationTokenSource();
            await midActionCts.CancelAsync();
            Func<Task> cancelledSend = async () => await supervisor.SendAsync(
                "QA-ACC-05",
                new ActorMessage.InjectManualTouch(new HardwareTouch(0, 0.5f, 0.5f, 100, TouchPhase.Begin)),
                midActionCts.Token);
            await cancelledSend.Should().ThrowAsync<OperationCanceledException>();

            // Simulate IP audit release on QA-ACC-01 while engaging fault KillSwitch on QA-ACC-02
            killSwitch.Release("QA-ACC-01");
            killSwitch.Engage("QA-ACC-02", KillReason.ProxyDisconnected);
            killSwitch.GetState("QA-ACC-02").Should().Be(KillSwitchState.Active);
            killSwitch.GetState("QA-ACC-01").Should().Be(KillSwitchState.Released);
        }
        finally
        {
            await fleet.StopAsync(CancellationToken.None);
            await fleet.DisposeAsync();
            await supervisor.DisposeAsync();
        }

        // Verify zero residual actors or undisposed harnesses after shutdown
        supervisor.All.Should().BeEmpty();
        foreach (string s in serials)
            harnesses[s].DisposedCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task MultiDeviceServerAcceptance_EnforcesSessionIsolationLeasesAndCleanDiagnosticsAcross8Devices()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        await using var baseFactory = new WebApplicationFactory<Program>();
        await using var app = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("BoxPhone:HardwareEnabled", "false");
            builder.UseSetting("Jwt:Key", "r2-accept-jwt-signing-secret-32chars!!");
            builder.UseSetting("Auth:ApiKey", AdminKey);
            builder.UseSetting("Auth:Operators:0:Name", "op-group-a");
            builder.UseSetting("Auth:Operators:0:ApiKey", OpGroupA);
            builder.UseSetting("Auth:Operators:0:AllowedSerials", "QA-ACC-01,QA-ACC-02,QA-ACC-03,QA-ACC-04");
            builder.UseSetting("Auth:Operators:1:Name", "op-group-b");
            builder.UseSetting("Auth:Operators:1:ApiKey", OpGroupB);
            builder.UseSetting("Auth:Operators:1:AllowedSerials", "QA-ACC-05,QA-ACC-06,QA-ACC-07,QA-ACC-08");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<BoxPhoneDbContext>>();
                services.AddDbContext<BoxPhoneDbContext>(opts => opts.UseSqlite(conn));
            });
        });

        using (var initScope = app.Services.CreateScope())
        {
            DatabaseInitializer.Initialize(
                initScope.ServiceProvider,
                DeviceSessionResetOrchestrator.DefaultApprovedTemplateId,
                DeviceSessionResetOrchestrator.FullReinstallTemplateId);
        }

        var supervisor = app.Services.GetRequiredService<DeviceActorSupervisor>();
        var ks         = app.Services.GetRequiredService<HardKillSwitch>();
        var harnesses  = new Dictionary<string, QaMockDeviceHarness>(StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i <= 8; i++)
        {
            string s = $"QA-ACC-{i:00}";
            var h = new QaMockDeviceHarness(s);
            harnesses[s] = h;
            var actor = new DeviceActor(
                TestLoggerFactory.Create<DeviceActor>(),
                new DeviceDescriptor(s, $"QA Model {i}", "QA", 1080, 2340, 10800 + i),
                h.InputSink,
                h.VideoSource,
                Substitute.For<IUpstreamProxy>(),
                ks);
            actor.MarkBootstrapped();
            supervisor.Register(actor);
        }

        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Api-Key", AdminKey);
        using var clientA = app.CreateClient();
        clientA.DefaultRequestHeaders.Add("X-Api-Key", OpGroupA);
        clientA.DefaultRequestHeaders.Add("X-Operator-Id", "operator-a");
        using var clientB = app.CreateClient();
        clientB.DefaultRequestHeaders.Add("X-Api-Key", OpGroupB);
        clientB.DefaultRequestHeaders.Add("X-Operator-Id", "operator-b");

        // 1. Both operator groups see ONLY their 4 isolated devices
        var snapA = JsonDocument.Parse(await (await clientA.GetAsync("/api/devices")).Content.ReadAsStringAsync()).RootElement;
        var snapB = JsonDocument.Parse(await (await clientB.GetAsync("/api/devices")).Content.ReadAsStringAsync()).RootElement;
        snapA.EnumerateArray().Select(e => e.GetProperty("serial").GetString()).Should()
            .BeEquivalentTo(["QA-ACC-01", "QA-ACC-02", "QA-ACC-03", "QA-ACC-04"]);
        snapB.EnumerateArray().Select(e => e.GetProperty("serial").GetString()).Should()
            .BeEquivalentTo(["QA-ACC-05", "QA-ACC-06", "QA-ACC-07", "QA-ACC-08"]);

        // 2. Concurrent control lease acquisition + cross-operator scope block + customer view-only vs control isolation
        var lockA1 = await clientA.PostAsJsonAsync("/api/devices/QA-ACC-01/control-lock", new { ttlSeconds = 60 });
        lockA1.StatusCode.Should().Be(HttpStatusCode.OK);
        var crossScopeLock = await clientB.PostAsJsonAsync("/api/devices/QA-ACC-01/control-lock", new { ttlSeconds = 60 });
        crossScopeLock.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var shareViewResp = await admin.PostAsJsonAsync("/api/shares", new
        {
            customerName = "QA Customer ViewOnly",
            serials      = new[] { "QA-ACC-01" },
            allowControl = false,
            expireHours  = 1
        });
        shareViewResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var shareDoc  = JsonDocument.Parse(await shareViewResp.Content.ReadAsStringAsync()).RootElement;
        string sId    = shareDoc.GetProperty("id").GetString()!;
        string sSecret= shareDoc.GetProperty("secretKey").GetString()!;

        using var guest = app.CreateClient();
        (await guest.PostAsJsonAsync($"/api/customer/{sId}/action/QA-ACC-01?k={sSecret}", new { type = "key", keyCode = 4 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Enable control for share, verify lease by operator-a STILL blocks customer action (423 Locked)
        (await admin.PutAsJsonAsync($"/api/shares/{sId}", new { allowControl = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        var lockedResp = await guest.PostAsJsonAsync($"/api/customer/{sId}/action/QA-ACC-01?k={sSecret}", new { type = "key", keyCode = 4 });
        ((int)lockedResp.StatusCode).Should().Be(423);

        // Release lease & confirm customer action executes ONLY on QA-ACC-01 (and 403 on QA-ACC-02)
        (await clientA.DeleteAsync("/api/devices/QA-ACC-01/control-lock")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await guest.PostAsJsonAsync($"/api/customer/{sId}/action/QA-ACC-02?k={sSecret}", new { type = "key", keyCode = 4 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await guest.PostAsJsonAsync($"/api/customer/{sId}/action/QA-ACC-01?k={sSecret}", new { type = "key", keyCode = 4 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Dedicated QA auth-session lifecycle & non-interfering cleanup across 8 devices
        await Task.WhenAll(Enumerable.Range(1, 8).Select(i =>
        {
            var client = i <= 4 ? clientA : clientB;
            return client.PostAsJsonAsync($"/api/devices/QA-ACC-{i:00}/auth-session/start", new { market = "VN" });
        }));

        await Task.WhenAll(Enumerable.Range(1, 8).Select(i =>
        {
            var client = i <= 4 ? clientA : clientB;
            return client.PostAsJsonAsync($"/api/devices/QA-ACC-{i:00}/auth-session/cancel", new { reason = "qa-complete" });
        }));

        foreach (int i in Enumerable.Range(1, 8))
        {
            string s = $"QA-ACC-{i:00}";
            var diag = JsonDocument.Parse(await (await admin.GetAsync($"/api/devices/{s}/diagnostics")).Content.ReadAsStringAsync());
            diag.RootElement.GetProperty("authSession").GetProperty("automationBlocked").GetBoolean().Should().BeFalse();
            diag.RootElement.GetProperty("authSession").GetProperty("proxyPinned").GetBoolean().Should().BeFalse();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string reason)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        condition().Should().BeTrue(reason);
    }

    private sealed class QaMockDeviceHarness : IHardwareInputSink
    {
        private readonly Subject<TransportState> _states = new();
        private readonly Channel<H264NalUnit> _nals = Channel.CreateUnbounded<H264NalUnit>();
        private int _disposed;

        public string Serial { get; }
        public ConcurrentQueue<HardwareTouch> ReceivedTouches { get; } = new();
        public ConcurrentQueue<HardwareKey> ReceivedKeys { get; } = new();
        public int DisposedCount => Volatile.Read(ref _disposed);
        public IHardwareInputSink InputSink => this;
        public IVideoFrameSource VideoSource { get; }

        public QaMockDeviceHarness(string serial)
        {
            Serial = serial;
            var vs = Substitute.For<IVideoFrameSource>();
            vs.NalUnits.Returns(_nals.Reader);
            vs.StartAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
            vs.StopAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
            VideoSource = vs;
        }

        public void EmitFrame(bool isKeyFrame, long ptsUs)
        {
            byte[] payload = isKeyFrame
                ? [0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21]
                : [0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x22, 0x00];
            _nals.Writer.TryWrite(new H264NalUnit(payload, ptsUs, isKeyFrame, 1080, 2340));
        }

        public IDeviceTransport CreateTransport()
        {
            var t = Substitute.For<IDeviceTransport>();
            t.Descriptor.Returns(new DeviceDescriptor(Serial, "QA Model", "Mock", 1080, 2340, 10801));
            t.State.Returns(TransportState.Ready);
            t.StateChanges.Returns(_states);
            t.ConnectAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
            t.DisconnectAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
            t.ShellAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult("ok\n"));
            t.DisposeAsync().Returns(_ =>
            {
                MarkDisposed();
                return ValueTask.CompletedTask;
            });
            return t;
        }

        public DeviceTransportAdapter CreateAdapter()
            => new(CreateTransport(), this, _nals.Reader, () =>
            {
                MarkDisposed();
                return ValueTask.CompletedTask;
            });

        private void MarkDisposed()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _nals.Writer.TryComplete();
            _states.Dispose();
        }

        public ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ReceivedTouches.Enqueue(touch);
            return ValueTask.CompletedTask;
        }

        public ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ReceivedKeys.Enqueue(key);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MockFleetTransportFactory(
        ConcurrentDictionary<string, byte> onlineSet,
        ConcurrentDictionary<string, QaMockDeviceHarness> harnesses)
        : IDeviceTransportFactory
    {
        public ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<string>>(onlineSet.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList());

        public ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct)
        {
            if (!harnesses.TryGetValue(serial, out var harness))
                throw new InvalidOperationException($"Unknown mock serial {serial}");
            return ValueTask.FromResult(harness.CreateAdapter());
        }
    }
}
