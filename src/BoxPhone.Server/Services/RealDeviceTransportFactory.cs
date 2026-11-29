// ===========================================================================
// BoxPhone.Server.Services — RealDeviceTransportFactory
// ===========================================================================
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Networking.Tunnel;
using BoxPhone.Networking.Upstream;
using BoxPhone.Runtime.Actors;
using BoxPhone.Runtime.Vision;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;
using BoxPhone.Shared.Abstractions;
using BoxPhone.Transport;
using BoxPhone.Transport.Adb;
using BoxPhone.Transport.Port;

namespace BoxPhone.Server.Services;

/// <summary>
/// Full production <see cref="IDeviceTransportFactory"/> backed by raw TCP ADB + scrcpy-server.
/// </summary>
public sealed class RealDeviceTransportFactory : IDeviceTransportFactory, IAsyncDisposable
{
    private readonly ILogger<RealDeviceTransportFactory> _log;
    private readonly ILoggerFactory                      _loggerFactory;
    private readonly AdbSmartSocketClient                _adb;
    private readonly ReversePortManager                  _portMgr;
    private readonly HardKillSwitch                      _killSwitch;
    private readonly IUpstreamProxyFactory               _proxyFactory;
    private readonly IServiceScopeFactory                _scopeFactory;
    private readonly PcUsbNetworkCoordinator             _netCoordinator;
    private readonly IHostEnvironment                    _env;
    private readonly Lazy<byte[]>                        _serverJar;
    private DateTimeOffset                               _lastAdbAutoStartAttempt     = DateTimeOffset.MinValue;
    private DateTimeOffset                               _lastOfflineReconnectAttempt = DateTimeOffset.MinValue;

    private readonly bool    _allowUnsafePcDirectNetwork;
    private readonly bool    _requireZeroTunStealth;
    private readonly string? _pcVpnAdapterName;

    public bool RequireZeroTunStealth => _requireZeroTunStealth;

    public RealDeviceTransportFactory(
        ILogger<RealDeviceTransportFactory> log,
        ILoggerFactory                      loggerFactory,
        HardKillSwitch                      killSwitch,
        IUpstreamProxyFactory               proxyFactory,
        IServiceScopeFactory                scopeFactory,
        PcUsbNetworkCoordinator             netCoordinator,
        IHostEnvironment                    env,
        IConfiguration                      config)
    {
        _log            = log;
        _loggerFactory  = loggerFactory;
        _killSwitch     = killSwitch;
        _proxyFactory   = proxyFactory;
        _scopeFactory   = scopeFactory;
        _netCoordinator = netCoordinator;
        _env            = env;
        _allowUnsafePcDirectNetwork = config.GetValue<bool>("BoxPhone:AllowUnsafePcDirectNetwork", false);
        _requireZeroTunStealth      = config.GetValue<bool>(
            NetworkLinkPolicy.RequireZeroTunConfigKey,
            NetworkLinkPolicy.RequireZeroTunStealth);
        _pcVpnAdapterName           = config["Networking:PcVpnAdapterName"];

        string adbHost = config["BoxPhone:AdbHost"] ?? "127.0.0.1";
        int    adbPort = config.GetValue<int>("BoxPhone:AdbPort", 5037);

        _adb     = new AdbSmartSocketClient(loggerFactory.CreateLogger<AdbSmartSocketClient>(), adbHost, adbPort);
        _portMgr = new ReversePortManager(loggerFactory.CreateLogger<ReversePortManager>(), _adb);
        ScrcpyControlRegistry.SetSharedAdb(_adb);

        _serverJar = new Lazy<byte[]>(() => LoadScrcpyServerJar(config, _log));
    }

    public async ValueTask<IReadOnlyList<string>> GetConnectedSerialsAsync(CancellationToken ct)
    {
        try
        {
            if (!await _adb.IsDaemonReachableAsync(250, ct))
            {
                TryAutoStartAdbDaemon();
                return Array.Empty<string>();
            }

            var fullList = await _adb.GetDeviceListAsync(ct);
            ScrcpyControlRegistry.UpdatePendingUsb(fullList);

            var offlineSerials = fullList
                .Where(d => string.Equals(d.State, "offline", StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Serial)
                .ToList();

            if (offlineSerials.Count > 0 &&
                DateTimeOffset.UtcNow - _lastOfflineReconnectAttempt >= TimeSpan.FromSeconds(12))
            {
                _lastOfflineReconnectAttempt = DateTimeOffset.UtcNow;
                _log.LogWarning(
                    "[USB] Phát hiện thiết bị ADB bị treo 'offline' ({Serials}) — đang tự động gửi host:reconnect-offline (nếu vẫn offline, hãy rút cáp USB cắm lại hoặc tắt/bật Gỡ lỗi USB trên điện thoại).",
                    string.Join(", ", offlineSerials));
                await _adb.ReconnectOfflineAsync(ct);
            }

            return fullList
                .Where(d => string.Equals(d.State, "device", StringComparison.Ordinal))
                .Select(d => d.Serial)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryAutoStartAdbDaemon();
            _log.LogDebug("ADB daemon not reachable yet: {Msg}", ex.Message);
            return Array.Empty<string>();
        }
    }

    private void TryAutoStartAdbDaemon()
    {
        if (DateTimeOffset.UtcNow - _lastAdbAutoStartAttempt < TimeSpan.FromSeconds(15)) return;
        _lastAdbAutoStartAttempt = DateTimeOffset.UtcNow;

        string? adbExe = FindAdbExecutable();
        if (adbExe is null) return;

        try
        {
            _log.LogInformation("Starting local ADB daemon via {AdbExe}...", adbExe);
            Process.Start(new ProcessStartInfo
            {
                FileName        = adbExe,
                Arguments       = "start-server",
                CreateNoWindow  = true,
                UseShellExecute = false
            });
        }
        catch { }
    }

    public static string? FindAdbExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetDir    = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetDir))
        {
            try
            {
                string? wg = Directory.GetFiles(wingetDir, "adb.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (wg is not null) return wg;
            }
            catch { }
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, "adb.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public async ValueTask<DeviceTransportAdapter> CreateAsync(string serial, CancellationToken ct)
    {
        // 0. Lock HardKillSwitch immediately on onboarding BEFORE any port/tunnel opens
        _killSwitch.EnsureDeviceRegistered(serial);
        _killSwitch.Engage(serial, KillReason.ProxyDisconnected);

        // 1. Wake screen, keep display on over USB & immediately disable WiFi/4G + clear Android http_proxy
        try
        {
            string wakeCmd = "input keyevent 224; wm dismiss-keyguard; settings put system screen_off_timeout 1800000; svc power stayon usb";
            if (_requireZeroTunStealth)
                wakeCmd += "; " + NetworkLinkPolicy.CleanupLegacyVpnPackagesCommand + "; " + NetworkLinkPolicy.ClearSystemHttpProxyCommand;
            if (!_allowUnsafePcDirectNetwork)
                wakeCmd += "; " + NetworkLinkPolicy.RadioCommand(_netCoordinator.KeepUnderlyingNetwork) + "; settings put global http_proxy :0";
            await _adb.ShellCommandAsync(serial, wakeCmd, ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Initial wake/radio shell non-fatal warning.", serial);
        }

        // 2. Query physical device dimensions & metadata via raw ADB socket
        var (width, height, model, _) = await _adb.GetDeviceInfoAsync(serial, ct);
        string manufacturer = "Android";
        try
        {
            string mfg = (await _adb.ShellCommandAsync(serial, "getprop ro.product.manufacturer", ct)).Trim();
            if (!string.IsNullOrWhiteSpace(mfg)) manufacturer = mfg;
        }
        catch { }

        // 3. Upsert device profile in SQLite WAL DB
        await UpsertDeviceInDbAsync(serial, model, manufacturer, width, height, ct);

        // 4. Connect transport (ADB handshake → reverse port 10800→108XX → push & start scrcpy-server)
        var prelimDescriptor = new DeviceDescriptor(serial, model, manufacturer, width, height, 10801);
        var transport = new DeviceTransportImpl(
            _loggerFactory.CreateLogger<DeviceTransportImpl>(),
            _adb,
            _portMgr,
            prelimDescriptor,
            _serverJar.Value);

        await transport.ConnectAsync(ct);

        int assignedPcPort = _portMgr.GetPort(serial) ?? 10801;

        // Also map phone:1080 → PC:assignedPcPort alongside phone:10800 → PC:assignedPcPort
        await _adb.SetupReversePortAsync(serial, 1080, assignedPcPort, ct);
        ReverseTunnelRegistry.Register(serial, assignedPcPort);

        // 5. Start local Dual-Protocol (HTTP + SOCKS5 + DNS-over-TCP) Bridge on 127.0.0.1:<assignedPcPort>
        //    Default (_allowUnsafePcDirectNetwork == false): strictly uses DatabaseUpstreamProxyFactory + HardKillSwitch Lock!
        IUpstreamProxy upstreamProxy;
        if (_allowUnsafePcDirectNetwork)
        {
            upstreamProxy = new DirectPcUpstreamProxy(
                allowUnsafePcDirectNetwork: _allowUnsafePcDirectNetwork,
                environmentName:            _env.EnvironmentName);
        }
        else if (!string.IsNullOrWhiteSpace(_pcVpnAdapterName))
        {
            upstreamProxy = new PcVpnAdapterUpstream(
                new PcVpnAdapterOptions(_pcVpnAdapterName.Trim()),
                _loggerFactory.CreateLogger<PcVpnAdapterUpstream>());
        }
        else
        {
            upstreamProxy = _proxyFactory.Create(serial);
        }
        var tunnelBridge = new Socks5TunnelBridge(
            _loggerFactory.CreateLogger<Socks5TunnelBridge>(),
            upstreamProxy,
            _killSwitch,
            serial,
            assignedPcPort);

        try
        {
            await tunnelBridge.StartAsync(ct);
        }
        catch
        {
            ReverseTunnelRegistry.Unregister(serial);
            await transport.DisposeAsync();
            throw;
        }

        // Activate & verify Assigned Proxy + Timezone sync in background (keeps HardKillSwitch LOCKED if no proxy assigned!)
        if (!_allowUnsafePcDirectNetwork)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500, CancellationToken.None);
                    for (int attempt = 1; attempt <= 3; attempt++)
                    {
                        var res = await _netCoordinator.ApplyAndVerifyDeviceNetworkAsync(
                            serial, forceRotate: false, ct: CancellationToken.None);
                        if (res.Success ||
                            res.Message.Contains("bắt buộc phải có 1 Proxy riêng biệt", StringComparison.Ordinal))
                        {
                            break;
                        }

                        if (attempt < 3)
                        {
                            _log.LogWarning(
                                "[{S}] Initial USB network activation attempt {Attempt}/3 did not succeed ({Msg}) — retrying in 2.5s...",
                                serial, attempt, res.Message);
                            await Task.Delay(2_500, CancellationToken.None);
                        }
                    }
                }
                catch { }
            });
        }
        else
        {
            _killSwitch.Release(serial);
            _log.LogWarning("[{S}] UNSAFE Dev-only AllowUnsafePcDirectNetwork=true — Kill-Switch RELEASED in Development.", serial);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500, CancellationToken.None);
                    await _netCoordinator.EnsureUsbCableTunnelAsync(_adb, serial, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "[{S}] Dev-mode USB cable tunnel bootstrap warning.", serial);
                }
            });
        }

        // 6. Wire H.264 NAL fan-out: ScrcpyVideoSocket → H264FrameDecoder + VideoNalBroadcaster + Actor
        var decoderChannel = Channel.CreateBounded<H264NalUnit>(new BoundedChannelOptions(64)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        var actorChannel = Channel.CreateBounded<H264NalUnit>(new BoundedChannelOptions(32)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = true
        });

        var decoder = new H264FrameDecoder(
            _loggerFactory.CreateLogger<H264FrameDecoder>(),
            decoderChannel,
            serial)
        {
            VisionFps = 20
        };
        decoder.Start(ct);

        var broadcaster = new VideoNalBroadcaster();
        DecoderRegistry.Register(serial, decoder);
        VideoFrameRegistry.RegisterBroadcaster(serial, broadcaster);

        Func<(int Width, int Height)> getScreenSize = () =>
        {
            int vw = transport.VideoSocket?.Width  ?? width;
            int vh = transport.VideoSocket?.Height ?? height;
            return (vw > 0 ? vw : width, vh > 0 ? vh : height);
        };

        if (transport.ControlSocket is not null)
            ScrcpyControlRegistry.Register(serial, transport.ControlSocket, getScreenSize);

        transport.OnScrcpyReconnected += (_, newCtrl) =>
        {
            ScrcpyControlRegistry.Register(serial, newCtrl, getScreenSize);
        };

        var pumpCts  = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pumpTask = Task.Run(async () =>
        {
            try
            {
                while (!pumpCts.Token.IsCancellationRequested)
                {
                    var currentVideo = transport.VideoSocket;
                    if (currentVideo is null)
                    {
                        await Task.Delay(200, pumpCts.Token);
                        continue;
                    }

                    await foreach (var nal in currentVideo.NalUnits.ReadAllAsync(pumpCts.Token))
                    {
                        decoderChannel.Writer.TryWrite(nal);
                        broadcaster.Publish(nal);
                        actorChannel.Writer.TryWrite(nal);
                    }

                    if (!pumpCts.Token.IsCancellationRequested)
                    {
                        await Task.Delay(200, pumpCts.Token);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[{S}] Video NAL pump stopped.", serial);
            }
            finally
            {
                decoderChannel.Writer.TryComplete();
                actorChannel.Writer.TryComplete();
                broadcaster.CompleteAll();
            }
        }, CancellationToken.None);

        var inputSink = new ScrcpyHardwareInputSink(
            () => transport.ControlSocket!,
            () =>
            {
                int vw = transport.VideoSocket?.Width  ?? width;
                int vh = transport.VideoSocket?.Height ?? height;
                return (vw > 0 ? vw : width, vh > 0 ? vh : height);
            });

        return new DeviceTransportAdapter(
            transport,
            inputSink,
            actorChannel.Reader,
            onDispose: async () =>
            {
                ScrcpyControlRegistry.Unregister(serial);
                VideoFrameRegistry.Unregister(serial);
                DecoderRegistry.Unregister(serial);
                ReverseTunnelRegistry.Unregister(serial);
                try { await _adb.RemoveReversePortAsync(serial, 1080, CancellationToken.None); } catch { }

                await pumpCts.CancelAsync();
                try { await pumpTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                pumpCts.Dispose();

                await decoder.DisposeAsync();
                await tunnelBridge.StopAsync();
            });
    }

    /// <summary>
    /// Enforces <see cref="NetworkLinkPolicy.RequireZeroTunStealth"/> on a target device:
    /// forbids <c>VpnApkBootstrapper</c> (<c>sockstun.apk</c>), strips residual VPN packages and global proxy flags,
    /// and verifies Root availability for <c>RootTProxyBootstrapper</c>. If Root is unavailable, engages
    /// <see cref="HardKillSwitch"/>, trips the <see cref="DeviceActor"/> circuit breaker, and throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public static async ValueTask EnsureZeroTunStealthRootOrThrowAsync(
        Func<string, string, CancellationToken, ValueTask<string>> shellExecutor,
        string                                                     serial,
        HardKillSwitch                                             killSwitch,
        DeviceActor?                                               actor = null,
        bool                                                       requireZeroTunStealth = true,
        CancellationToken                                          ct = default)
    {
        if (!requireZeroTunStealth)
            return;

        await shellExecutor(
            serial,
            NetworkLinkPolicy.CleanupLegacyVpnPackagesCommand + "; " + NetworkLinkPolicy.ClearSystemHttpProxyCommand,
            ct);

        string rootOut = await shellExecutor(serial, "su -c 'id -u' 2>/dev/null || echo NO_ROOT", ct);
        bool hasRoot = rootOut.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(line => string.Equals(line.Trim(), "0", StringComparison.Ordinal));

        if (!hasRoot)
        {
            killSwitch.Engage(serial, KillReason.ProxyDisconnected);
            const string reason =
                "RequireZeroTunStealth=true: Thiết bị không có quyền Root để chạy RootTProxyBootstrapper (Zero-TUN). " +
                "VpnApkBootstrapper (sockstun.apk / tun0) bị cấm tuyệt đối — đã mở CircuitBreaker và khóa HardKillSwitch!";
            actor?.TripCircuitBreaker(reason);
            throw new InvalidOperationException(reason);
        }
    }

    private async Task UpsertDeviceInDbAsync(
        string serial, string model, string manufacturer, int width, int height, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var entity = await db.Devices.FindAsync([serial], ct);
            if (entity is null)
            {
                entity = new DeviceEntity
                {
                    Serial       = serial,
                    DisplayName  = model != "Unknown" ? model : serial,
                    Model        = model,
                    Manufacturer = manufacturer,
                    ScreenWidth  = width,
                    ScreenHeight = height,
                    NetworkMode  = "pc-proxy",
                    LastSeenUtc  = DateTimeOffset.UtcNow
                };
                db.Devices.Add(entity);
            }
            else
            {
                entity.Model        = model;
                entity.Manufacturer = manufacturer;
                entity.ScreenWidth  = width;
                entity.ScreenHeight = height;
                if (string.IsNullOrWhiteSpace(entity.NetworkMode) || entity.NetworkMode == "pc-direct")
                    entity.NetworkMode = "pc-proxy";
                entity.LastSeenUtc  = DateTimeOffset.UtcNow;
            }

            if (string.IsNullOrWhiteSpace(entity.AssignedProxyId))
            {
                var usedIds = await db.Devices
                    .Where(d => d.AssignedProxyId != null && d.Serial != serial)
                    .Select(d => d.AssignedProxyId!)
                    .ToListAsync(ct);

                var freeProxy = await db.ProxyProfiles
                    .FirstOrDefaultAsync(p => !usedIds.Contains(p.Id), ct);

                if (freeProxy is not null)
                {
                    entity.AssignedProxyId = freeProxy.Id;
                    entity.ProxyProfileId  = freeProxy.Id;
                    entity.NetworkMode     = "pc-proxy";
                    _log.LogInformation("[{S}] Auto-assigned proxy {Host}:{Port} from pool.",
                        serial, freeProxy.Host, freeProxy.Port);
                }
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[{S}] Could not upsert DeviceEntity in SQLite.", serial);
        }
    }

    private static byte[] LoadScrcpyServerJar(IConfiguration config, ILogger log)
    {
        var candidates = new List<string>();

        string? configured = config["BoxPhone:ScrcpyServerPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            candidates.Add(configured);

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy-server"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy-server.jar"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "tools", "scrcpy-server"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "tools", "scrcpy-server.jar"));

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                candidates.Add(Path.Combine(dir, "scrcpy-server"));
                candidates.Add(Path.Combine(dir, "scrcpy-server.jar"));
            }
            catch { }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetDir    = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetDir))
        {
            try
            {
                foreach (string found in Directory.GetFiles(wingetDir, "scrcpy-server", SearchOption.AllDirectories))
                    candidates.Add(found);
            }
            catch { }
        }

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                byte[] bytes = File.ReadAllBytes(path);
                log.LogInformation("Loaded scrcpy-server binary ({Bytes} bytes) from {Path}", bytes.Length, path);
                return bytes;
            }
        }

        throw new FileNotFoundException(
            "scrcpy-server binary not found. Place scrcpy-server in tools/ or install scrcpy on PATH.");
    }

    public async ValueTask DisposeAsync() => await _adb.DisposeAsync();
}
