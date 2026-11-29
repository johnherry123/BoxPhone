// ===========================================================================
// BoxPhone.NetworkHarness — Layer 1 + Layer 2 Integration Test Console
//
// USAGE:
//   dotnet run --project tools/BoxPhone.NetworkHarness -- \
//       --serial <DEVICE_SERIAL>  \
//       --mode   ext              \  # ext = ExternalSocks5 | dcom = DcomHiLink
//       --host   <proxy_host>     \  # (ext mode) SOCKS5 proxy host
//       --port   <proxy_port>     \  # (ext mode) SOCKS5 proxy port
//       --user   <username>       \  # (ext mode) RFC 1929 username
//       --pass   <password>       \  # (ext mode) RFC 1929 password
//       --reset  <reset_url>      \  # (ext mode) HTTP GET rotation URL
//       --nic    <192.168.8.100>  \  # (dcom mode) NIC IP of Dcom card
//
// WHAT IT TESTS (automated):
//   Step 0 : ADB daemon check → list connected devices.
//   Step 1 : Setup reverse port phone:10800 → PC:10801 for target serial.
//   Step 2 : Start Socks5TunnelBridge on 127.0.0.1:<allocated_port>.
//            KillSwitch state = Active (default). Print state.
//   Step 3 : Attempt connection through kill-switch (must FAIL → socket rejected).
//   Step 4 : Rotate IP via proxy provider.
//   Step 5 : Run IpAuditorService.VerifyWithRetryAsync() (3 retries).
//   Step 6 : If audit passed → DisengageKillSwitch → print new IP, latency, ASN, TZ.
//   Step 7 : Attempt connection through bridge (must SUCCEED after unlock).
//   Step 8 : Re-engage kill-switch → verify connection fails again.
//   Step 9 : Teardown: stop bridge, remove reverse port, print stats.
// ===========================================================================
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using BoxPhone.Transport.Adb;
using BoxPhone.Transport.Port;
using BoxPhone.Networking;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.IpVerification;
using BoxPhone.Networking.Tunnel;
using BoxPhone.Networking.Upstream;
using BoxPhone.Shared.Models;
using BoxPhone.Shared.Abstractions;

using BoxPhone.Transport.Bootstrapping;

// ── Parse CLI args ─────────────────────────────────────────────────────────────
string? serial     = Arg("--serial");
string  mode       = Arg("--mode")    ?? "ext";
string? proxyHost  = Arg("--host");
string? proxyPort  = Arg("--port");
string? user       = Arg("--user");
string? pass       = Arg("--pass");
string? resetUrl   = Arg("--reset");
string? nicIp      = Arg("--nic");
string? vpnAdapter = Arg("--adapter") ?? "auto";

// ── DI setup ───────────────────────────────────────────────────────────────────
var services = new ServiceCollection()
    .AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Information))
    .AddSingleton<AdbSmartSocketClient>()
    .AddSingleton<ReversePortManager>()
    .AddBoxPhoneNetworking()
    .BuildServiceProvider();

var log        = services.GetRequiredService<ILogger<Program>>();
var adb        = services.GetRequiredService<AdbSmartSocketClient>();
var portMgr    = services.GetRequiredService<ReversePortManager>();
var killSwitch = services.GetRequiredService<HardKillSwitch>();
var auditor    = services.GetRequiredService<IpAuditorService>();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

Banner("BoxPhone Network Harness — Layer 1 + 2 Integration Test");

// ── Step 0: ADB daemon check ───────────────────────────────────────────────────
Step(0, "ADB daemon check");
var deviceSerials = await adb.GetDeviceSerialsAsync(cts.Token);
if (deviceSerials.Count == 0)
{
    log.LogError("No devices found. Connect an Android device with USB debugging enabled.");
    return 1;
}

if (string.IsNullOrEmpty(serial))
{
    serial = deviceSerials[0];
    log.LogInformation("Auto-selected device: {Serial}", serial);
}
else if (!deviceSerials.Contains(serial))
{
    log.LogError("Device {Serial} not found. Available: {All}", serial, string.Join(", ", deviceSerials));
    return 1;
}
log.LogInformation("✔ ADB daemon OK. Using device: {Serial}", serial);

// ── Build upstream proxy ───────────────────────────────────────────────────────
IUpstreamProxy upstream;
if (string.Equals(mode, "vpn", StringComparison.OrdinalIgnoreCase))
{
    upstream = new PcVpnAdapterUpstream(
        new PcVpnAdapterOptions(vpnAdapter ?? "auto"),
        services.GetRequiredService<ILogger<PcVpnAdapterUpstream>>());
    log.LogInformation("Proxy mode: PcVpnAdapter (Adapter={Adapter})", vpnAdapter);
}
else if (string.Equals(mode, "dcom", StringComparison.OrdinalIgnoreCase))
{
    if (string.IsNullOrEmpty(nicIp))
        throw new ArgumentException("--nic is required in dcom mode.");
    upstream = new DcomHiLinkProxy(
        services.GetRequiredService<ILogger<DcomHiLinkProxy>>(),
        new DcomHiLinkOptions(nicIp));
    log.LogInformation("Proxy mode: DcomHiLink (NIC={Nic})", nicIp);
}
else
{
    if (string.IsNullOrEmpty(proxyHost) || string.IsNullOrEmpty(proxyPort) || string.IsNullOrEmpty(resetUrl))
        throw new ArgumentException("--host, --port, --reset are required in ext mode.");
    upstream = new ExternalSocks5Proxy(
        services.GetRequiredService<ILogger<ExternalSocks5Proxy>>(),
        new ExternalSocks5Options(
            Host:         proxyHost,
            Port:         int.Parse(proxyPort),
            Username:     user ?? string.Empty,
            Password:     pass ?? string.Empty,
            ResetLinkUrl: resetUrl));
    log.LogInformation("Proxy mode: ExternalSocks5 ({Host}:{Port})", proxyHost, proxyPort);
}

// ── Step 1: Reverse port ───────────────────────────────────────────────────────
Step(1, $"Setup reverse port {serial}:10800 → PC:allocated");
int bridgePort = await portMgr.AllocateAndSetupAsync(serial, cts.Token);
await adb.SetupReversePortAsync(serial, 1080, bridgePort, cts.Token);
log.LogInformation("✔ Reverse tunnel established. PC port: {P}", bridgePort);

if (string.Equals(mode, "vpn", StringComparison.OrdinalIgnoreCase))
{
    var rootBootstrapper = new RootTProxyBootstrapper(adb, log, keepUnderlyingNetwork: true);
    bool rootOk = await rootBootstrapper.EnsureTunnelAsync(serial, cts.Token);
    log.LogInformation("RootTProxyBootstrapper result: {Ok}", rootOk);
}

// ── Step 2: Start Socks5TunnelBridge ──────────────────────────────────────────
Step(2, $"Start Socks5TunnelBridge on 127.0.0.1:{bridgePort}");
await using var bridge = new Socks5TunnelBridge(
    services.GetRequiredService<ILogger<Socks5TunnelBridge>>(),
    upstream,
    killSwitch,
    serial,
    bridgePort);

await bridge.StartAsync(cts.Token);
log.LogInformation("✔ Bridge started. Kill-Switch state = {State}",
    killSwitch.GetState(serial));
Check(killSwitch.GetState(serial) == KillSwitchState.Active,
    "Kill-Switch must be Active by default");

// ── Step 3: Connection attempt while kill-switch is Active ─────────────────────
Step(3, "Connection attempt through bridge (Kill-Switch=Active, must FAIL)");
bool connFailedCorrectly = await TryTcpConnectAsync(bridgePort);
Check(!connFailedCorrectly, "Connection should be rejected when Kill-Switch is Active");
log.LogInformation("✔ Kill-Switch correctly rejected connection.");

// ── Step 4: Rotate IP ─────────────────────────────────────────────────────────
Step(4, "IP rotation via proxy provider");
string oldIp;
try { oldIp = await upstream.GetCurrentPublicIpAsync(cts.Token); }
catch { oldIp = string.Empty; }
log.LogInformation("Current (pre-rotation) IP: {Ip}", string.IsNullOrEmpty(oldIp) ? "(unknown)" : oldIp);

IpRotationResult rotationResult = await upstream.RotateIpAsync(cts.Token);
log.LogInformation("Rotation result: Success={S}, NewIp={N}, OldIp={O}, Reason={R}",
    rotationResult.Success, rotationResult.NewIp, rotationResult.OldIp, rotationResult.FailureReason);

// ── Step 5: IP Audit ───────────────────────────────────────────────────────────
Step(5, "IP audit (IpAuditorService, maxRetries=3, latency<300ms)");
var auditOutcome = await auditor.VerifyWithRetryAsync(
    proxy:         upstream,
    oldIp:         oldIp,
    deviceTimezone: "Asia/Ho_Chi_Minh",
    maxRetries:    3,
    ct:            cts.Token);

log.LogInformation(
    "Audit outcome: ShouldRelease={SR}, Attempts={A}, " +
    "IP={Ip}, ASN={Asn}, ISP={Isp}, Latency={L}ms, TZ={Tz}",
    auditOutcome.ShouldRelease,
    auditOutcome.AttemptsTaken,
    auditOutcome.FinalResult.NewIp,
    auditOutcome.FinalResult.Asn,
    auditOutcome.FinalResult.Isp,
    auditOutcome.FinalResult.LatencyMs,
    auditOutcome.FinalResult.TimezoneId);

if (!auditOutcome.ShouldRelease)
{
    log.LogError(
        "IP audit FAILED — Kill-Switch remains ACTIVE. Reason: {Reason}",
        auditOutcome.FinalResult.FailureReason);
    log.LogWarning("Skipping steps 6–8 (kill-switch locked). Check your proxy config.");

    await bridge.StopAsync();
    await portMgr.ReleaseAsync(serial, cts.Token);
    return 2;
}

// ── Step 6: Release kill-switch ────────────────────────────────────────────────
Step(6, "Release Kill-Switch (all audits passed)");
killSwitch.Release(serial);
Check(killSwitch.GetState(serial) == KillSwitchState.Released,
    "Kill-Switch must be Released after successful audit");

log.LogInformation("✔ Kill-Switch RELEASED.");
log.LogInformation("  New IP:   {Ip}",    auditOutcome.FinalResult.NewIp);
log.LogInformation("  ASN:      {Asn}",   auditOutcome.FinalResult.Asn);
log.LogInformation("  ISP:      {Isp}",   auditOutcome.FinalResult.Isp);
log.LogInformation("  Latency:  {L}ms",   auditOutcome.FinalResult.LatencyMs);
log.LogInformation("  Timezone: {Tz}",    auditOutcome.FinalResult.TimezoneId);

// ── Step 7: Connection through bridge (kill-switch released) ───────────────────
Step(7, "Connection attempt through bridge (Kill-Switch=Released, must SUCCEED)");
bool connSucceeded = await TryTcpConnectAsync(bridgePort);
Check(connSucceeded, "Connection should succeed when Kill-Switch is Released");
log.LogInformation("✔ TCP connection accepted by bridge.");

// ── Step 8: Re-engage kill-switch ─────────────────────────────────────────────
Step(8, "Re-engage Kill-Switch → verify connection fails again");
killSwitch.Engage(serial, KillReason.ManualOverride);
Check(killSwitch.GetState(serial) == KillSwitchState.Active,
    "Kill-Switch must be Active after Engage");

bool connFailedAfterReLock = await TryTcpConnectAsync(bridgePort);
Check(!connFailedAfterReLock, "Connection should be rejected after kill-switch re-engaged");
log.LogInformation("✔ Kill-Switch re-engaged correctly.");

// ── Step 9: Teardown ───────────────────────────────────────────────────────────
Step(9, "Teardown");
await bridge.StopAsync();
var (active, accepted, rejected, bytes) = bridge.GetStats();
log.LogInformation(
    "Bridge stats: active={A}, accepted={Acc}, rejected={Rej}, bytes={B}",
    active, accepted, rejected, bytes);

await portMgr.ReleaseAsync(serial, cts.Token);
log.LogInformation("✔ Reverse port released.");

Banner("ALL STEPS PASSED ✔");
return 0;

// =============================================================================
// Helpers
// =============================================================================

static string? Arg(string name)
{
    var args = Environment.GetCommandLineArgs();
    int idx  = Array.IndexOf(args, name);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

static void Step(int n, string desc)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"\n── Step {n}: {desc} {new string('─', Math.Max(0, 60 - desc.Length - 10))}");
    Console.ResetColor();
}

static void Banner(string msg)
{
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n═══ {msg} ═══\n");
    Console.ResetColor();
}

static void Check(bool condition, string message)
{
    if (!condition)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[ASSERTION FAILED] {message}");
        Console.ResetColor();
        throw new InvalidOperationException($"Harness assertion failed: {message}");
    }
}

/// <summary>
/// Thử mở TCP connection tới 127.0.0.1:port.
/// Returns true nếu kết nối thành công; false nếu bị từ chối/RST.
/// </summary>
static async Task<bool> TryTcpConnectAsync(int port)
{
    try
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await sock.ConnectAsync(IPAddress.Loopback, port, timeoutCts.Token);
        try { sock.Close(0); } catch { }
        return true;
    }
    catch
    {
        return false;
    }
}
