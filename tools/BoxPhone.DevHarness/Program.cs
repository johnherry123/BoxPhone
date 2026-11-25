// ===========================================================================
// BoxPhone.DevHarness — Console Integration Test Harness
//
// USAGE:
//   1. Place scrcpy-server.jar (from https://github.com/Genymobile/scrcpy/releases)
//      next to this .csproj  –OR–  set env SCRCPY_JAR=/path/to/scrcpy-server.jar
//   2. Connect Samsung Note 9 (or any Android device) via USB.
//   3. Ensure ADB daemon is running:  adb start-server
//   4. dotnet run --project tools/BoxPhone.DevHarness
//
// WHAT IT TESTS:
//   ✔ ADB daemon reachable on 127.0.0.1:5037 (raw TCP, NO adb.exe fork)
//   ✔ host:track-devices: instant attach detection on USB plug
//   ✔ GetDeviceInfoAsync: reads screen size + Android version
//   ✔ Reverse port: phone:10800 → PC:10801
//   ✔ scrcpy-server launch + socket connect
//   ✔ Receives at least one H.264 NAL unit (SPS/PPS config packet)
//   ✔ Sends a smooth Cubic-Bezier swipe across the screen via UHID
//   ✔ Cleans up: kills reverse port, disposes scrcpy, releases all sockets
// ===========================================================================
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using BoxPhone.Transport;
using BoxPhone.Transport.Adb;
using BoxPhone.Transport.Port;
using BoxPhone.Shared.Models;

// ── DI setup ─────────────────────────────────────────────────────────────────
var services = new ServiceCollection()
    .AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Debug))
    .AddSingleton<AdbSmartSocketClient>()
    .AddSingleton<ReversePortManager>()
    .BuildServiceProvider();

var log       = services.GetRequiredService<ILogger<Program>>();
var adb       = services.GetRequiredService<AdbSmartSocketClient>();
var portMgr   = services.GetRequiredService<ReversePortManager>();

// ── Resolve scrcpy-server.jar ─────────────────────────────────────────────────
byte[] serverJar = ResolveServerJar(log);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    log.LogWarning("Ctrl+C received — shutting down...");
    cts.Cancel();
};

log.LogInformation("BoxPhone DevHarness started. Waiting for device (Ctrl+C to exit)...");

// ── Step 1: ADB daemon check ──────────────────────────────────────────────────
log.LogInformation("── Step 1: ADB daemon ping ─────────────────────────────────");
try
{
    var serials = await adb.GetDeviceSerialsAsync(cts.Token);
    if (serials.Count == 0)
        log.LogWarning("No devices in 'device' state. Connect a device and ensure USB debugging is on.");
    else
        log.LogInformation("Devices currently ready: [{Serials}]",
                           string.Join(", ", serials));
}
catch (AdbException ex)
{
    log.LogError(ex, "ADB daemon not reachable. Run 'adb start-server' first.");
    return 1;
}

// ── Step 2: Start device monitor, wait for first attach ──────────────────────
log.LogInformation("── Step 2: Waiting for device attach event ─────────────────");
await using var monitor = new AdbDeviceMonitor(
    services.GetRequiredService<ILogger<AdbDeviceMonitor>>());
monitor.Start();

string? targetSerial = null;
await foreach (var evt in monitor.Events.ReadAllAsync(cts.Token))
{
    if (evt.IsAttached)
    {
        log.LogInformation("✔ Device attached: {Serial} (state={State})", evt.Serial, evt.State);
        targetSerial = evt.Serial;
        break;
    }
}

if (cts.IsCancellationRequested || targetSerial is null)
{
    log.LogWarning("Cancelled before device attached.");
    return 0;
}

// ── Step 3: Device info ────────────────────────────────────────────────────────
log.LogInformation("── Step 3: Reading device info ─────────────────────────────");
var (w, h, model, androidVer) = await adb.GetDeviceInfoAsync(targetSerial, cts.Token);
log.LogInformation("✔ {Serial}: {Model}, Android {Ver}, {W}×{H}px",
                   targetSerial, model, androidVer, w, h);

var descriptor = new DeviceDescriptor(
    Serial:          targetSerial,
    Model:           model,
    Manufacturer:    "Samsung",
    ScreenWidth:     w,
    ScreenHeight:    h,
    ReversePort:     10801);

// ── Step 4: Full transport bootstrap ─────────────────────────────────────────
log.LogInformation("── Step 4: Full transport bootstrap ────────────────────────");
await using var transport = new DeviceTransportImpl(
    services.GetRequiredService<ILogger<DeviceTransportImpl>>(),
    adb,
    portMgr,
    descriptor,
    serverJar);

try
{
    await transport.ConnectAsync(cts.Token);
    log.LogInformation("✔ Transport state: {State}", transport.State);
}
catch (Exception ex)
{
    log.LogError(ex, "Transport connect failed. Check logcat for scrcpy-server errors.");
    return 1;
}

// ── Step 5: Receive first H.264 NAL unit ─────────────────────────────────────
log.LogInformation("── Step 5: Waiting for first H.264 NAL unit ────────────────");
var videoReader = transport.VideoSocket!.NalUnits;
using var nalCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

H264NalUnit? firstNal = null;
try
{
    await foreach (var nal in videoReader.ReadAllAsync(nalCts.Token))
    {
        firstNal = nal;
        log.LogInformation(
            "✔ NAL unit: {Bytes} bytes, PTS={Pts}µs, KeyFrame={KF}, Resolution={W}×{H}",
            nal.Data.Length, nal.PresentationTimestampUs, nal.IsKeyFrame, nal.Width, nal.Height);
        break; // Got one — that's enough for the harness
    }
}
catch (OperationCanceledException)
{
    log.LogWarning("Timeout waiting for NAL unit. scrcpy may have failed to encode.");
}

if (firstNal is null)
{
    log.LogError("No NAL unit received. See above logs for scrcpy-server errors.");
    return 1;
}

// ── Step 6: Send a smooth Bezier swipe (scroll down) ─────────────────────────
log.LogInformation("── Step 6: Injecting swipe gesture ─────────────────────────");
var ctrl = transport.ControlSocket!;

// Swipe from bottom-centre (0.5, 0.75) to top-centre (0.5, 0.25)
// Cubic Bezier with 20 intermediate points, biological easing
var from = new System.Drawing.PointF(0.5f, 0.75f);
var to   = new System.Drawing.PointF(0.5f, 0.25f);

// Build MOVE events manually (HumanizerEngine is in BoxPhone.Runtime; use inline here)
int steps    = 22;
var holdTouch = new HardwareTouch(0, from.X, from.Y, 180, TouchPhase.Begin);
await ctrl.InjectTouchAsync(holdTouch, descriptor.ScreenWidth, descriptor.ScreenHeight, cts.Token);
await Task.Delay(16); // 1 frame

for (int step = 1; step <= steps; step++)
{
    double t     = (double)step / (steps + 1);
    double eased = t < 0.25 ? (t * t) / 0.5 : t > 0.75 ? 1 - ((1 - t) * (1 - t)) / 0.5 : t;

    float nx = (float)(from.X + (to.X - from.X) * eased);
    float ny = (float)(from.Y + (to.Y - from.Y) * eased);

    var move = new HardwareTouch(0, nx, ny, 170, TouchPhase.Move);
    await ctrl.InjectTouchAsync(move, descriptor.ScreenWidth, descriptor.ScreenHeight, cts.Token);
    await Task.Delay(14); // ~16 ms ≈ 60 fps
}

var upTouch = new HardwareTouch(0, to.X, to.Y, 0, TouchPhase.End);
await ctrl.InjectTouchAsync(upTouch, descriptor.ScreenWidth, descriptor.ScreenHeight, cts.Token);
log.LogInformation("✔ Swipe injected ({Steps} MOVE events). Check the phone screen.", steps);

// ── Step 7: Hold for a moment then clean up ───────────────────────────────────
log.LogInformation("── Step 7: Holding 3 s then disconnecting ───────────────────");
try { await Task.Delay(3000, cts.Token); }
catch (OperationCanceledException) { }

log.LogInformation("── Cleanup ──────────────────────────────────────────────────");
await transport.DisconnectAsync();
log.LogInformation("✔ All OK. Transport clean disconnect complete.");

return 0;

// ── Helper: resolve scrcpy-server.jar ────────────────────────────────────────
static byte[] ResolveServerJar(ILogger log)
{
    // Priority 1: environment variable
    string? envPath = Environment.GetEnvironmentVariable("SCRCPY_JAR");
    if (envPath is not null && File.Exists(envPath))
    {
        log.LogInformation("scrcpy-server.jar loaded from SCRCPY_JAR={Path}", envPath);
        return File.ReadAllBytes(envPath);
    }

    // Priority 2: embedded resource (if jar was placed next to .csproj at build time)
    var asm = Assembly.GetExecutingAssembly();
    string? resName = Array.Find(asm.GetManifestResourceNames(),
                                  n => n.EndsWith("scrcpy-server.jar", StringComparison.Ordinal));
    if (resName is not null)
    {
        using var stream = asm.GetManifestResourceStream(resName)!;
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        log.LogInformation("scrcpy-server.jar loaded from embedded resource ({Bytes} bytes).",
                           bytes.Length);
        return bytes;
    }

    // Priority 3: beside the executable
    string exeDir  = AppContext.BaseDirectory;
    string jarPath = Path.Combine(exeDir, "scrcpy-server.jar");
    if (File.Exists(jarPath))
    {
        log.LogInformation("scrcpy-server.jar loaded from {Path}", jarPath);
        return File.ReadAllBytes(jarPath);
    }

    // Not found — warn and return empty. Transport will push 0 bytes and scrcpy will fail
    // at server startup — which is caught and logged in the harness.
    log.LogWarning(
        "scrcpy-server.jar not found!\n" +
        "  Set SCRCPY_JAR=/path/to/scrcpy-server.jar   -OR-\n" +
        "  Copy scrcpy-server.jar next to the .csproj  -OR-\n" +
        "  Download from https://github.com/Genymobile/scrcpy/releases");
    return [];
}

