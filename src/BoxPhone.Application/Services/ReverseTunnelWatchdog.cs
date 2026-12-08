// ===========================================================================
// BoxPhone.Server.Services — Reverse-tunnel heartbeat
//
// A short USB glitch makes adbd on the phone silently drop every `adb reverse`
// mapping (phone:10800/1080 → PC bridge). The phone then has NO route to the
// per-device SOCKS5 bridge, and apps either hang or — on a rooted phone with a
// real underlying network — could fall back to a direct connection.
//
// Every N seconds (default 2) we compare `reverse:list-forward` with the
// mappings the bridge needs. On a miss:
//   1. HardKillSwitch ENGAGED immediately (all PC-side sockets RST),
//   2. mappings are re-created,
//   3. the kill-switch is only released again after the proxy/IP is re-verified.
// ===========================================================================
using System.Collections.Concurrent;
using BoxPhone.Networking.KillSwitch;
using BoxPhone.Android.Bootstrapping;
using BoxPhone.Android.Port;

namespace BoxPhone.Application.Services;

/// <summary>serial → PC bridge port, registered by <see cref="RealDeviceTransportFactory"/>.</summary>
public static class ReverseTunnelRegistry
{
    private static readonly ConcurrentDictionary<string, int> Ports = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string serial, int pcPort)   => Ports[serial] = pcPort;
    public static void Unregister(string serial)             => Ports.TryRemove(serial, out _);
    public static bool TryGetPort(string serial, out int p)  => Ports.TryGetValue(serial, out p);
}

public sealed class ReverseTunnelWatchdog : BackgroundService
{
    private readonly DeviceActorSupervisor            _supervisor;
    private readonly PcUsbNetworkCoordinator          _net;
    private readonly HardKillSwitch                   _killSwitch;
    private readonly ILogger<ReverseTunnelWatchdog>   _log;
    private readonly TimeSpan                         _interval;
    private readonly bool                             _unsafeDirect;

    private readonly ConcurrentDictionary<string, (int Failures, DateTimeOffset NextTry)> _reverseBackoff
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Failures, DateTimeOffset NextTry)> _healthBackoff
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _probeTicks
        = new(StringComparer.OrdinalIgnoreCase);

    public ReverseTunnelWatchdog(
        DeviceActorSupervisor          supervisor,
        PcUsbNetworkCoordinator        net,
        HardKillSwitch                 killSwitch,
        IConfiguration                 config,
        ILogger<ReverseTunnelWatchdog> log)
    {
        _supervisor   = supervisor;
        _net          = net;
        _killSwitch   = killSwitch;
        _log          = log;
        _interval     = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("BoxPhone:ReverseHeartbeatSeconds", 2), 1, 30));
        _unsafeDirect = config.GetValue("BoxPhone:AllowUnsafePcDirectNetwork", false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // let the fleet manager bring devices up first
        try { await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken); } catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snapshots = _supervisor.GetAllSnapshots();
                var activePorts = new List<(string Serial, int PcPort)>(snapshots.Count);
                foreach (var snap in snapshots)
                {
                    if (snap.State is DeviceLifecycleState.Offline or DeviceLifecycleState.Bootstrapping
                        or DeviceLifecycleState.ResettingSession or DeviceLifecycleState.ShuttingDown)
                        continue;
                    if (!ReverseTunnelRegistry.TryGetPort(snap.Serial, out int pcPort)) continue;
                    activePorts.Add((snap.Serial, pcPort));
                }

                if (activePorts.Count > 0)
                {
                    await Task.WhenAll(activePorts.Select(p => CheckDeviceAsync(p.Serial, p.PcPort, stoppingToken)));
                }

                PruneStaleDeviceTracking();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogDebug(ex, "[ReverseHeartbeat] tick warning."); }

            try { await Task.Delay(_interval, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Returns true when the tunnel was healthy (or successfully repaired).</summary>
    internal async Task<bool> CheckDeviceAsync(string serial, int pcPort, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb;
        if (adb is null) return true;

        IReadOnlyList<(int PhonePort, int PcPort)> actual;
        try { actual = await adb.ListReversePortsAsync(serial, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogDebug("[{S}] Reverse heartbeat: device unreachable ({Msg}).", serial, ex.Message);
            return false; // detach handling belongs to DeviceFleetManager
        }

        var missing = ReverseTunnelHealth.FindMissing(actual, pcPort);
        if (missing.Count == 0)
        {
            _reverseBackoff.TryRemove(serial, out _);

            if (!_unsafeDirect)
            {
                int tick = _probeTicks.AddOrUpdate(serial, 1, static (_, prev) => prev + 1);
                if (tick % 5 == 0)
                {
                    bool tunnelNeedsRepair = false;
                    try
                    {
#pragma warning disable CS0618
                        string probe = await adb.ShellCommandAsync(
                            serial,
                            $"if [ -f {RootTProxyBootstrapper.ReadyMarker} ]; then {RootTProxyBootstrapper.HealthProbeCommand}; " +
                            $"elif [ -f {VpnApkBootstrapper.ReadyMarker} ]; then ({VpnApkBootstrapper.HealthProbeCommand}); " +
                            "else echo NO_MARKER; fi",
                            ct);

                        if (probe.Contains("NO_MARKER", StringComparison.Ordinal))
                        {
                            // Neither root sing-box nor VPN marker exists yet
                        }
                        else if (probe.Contains("NO_ROOT_MARKER", StringComparison.Ordinal))
                        {
                            tunnelNeedsRepair = true;
                        }
                        else if (!probe.Contains("BP_SINGBOX_ACTIVE", StringComparison.Ordinal) &&
                                 !VpnApkBootstrapper.IsVpnTunnelHealthy(probe))
                        {
                            tunnelNeedsRepair = true;
                        }
#pragma warning restore CS0618
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* ignore transient shell hiccup */ }

                    if (tunnelNeedsRepair)
                    {
                        if (_healthBackoff.TryGetValue(serial, out var vb) && DateTimeOffset.UtcNow < vb.NextTry)
                            return false;

                        _killSwitch.Engage(serial, KillReason.ProxyDisconnected);
                        _log.LogWarning("[{S}] In-device proxy/VPN health check failed — re-applying tunnel.", serial);
                        var healRes = await _net.ApplyAndVerifyDeviceNetworkAsync(
                            serial, forceRotate: false, ct: ct, isBackgroundPoll: false);
                        if (!healRes.Success)
                        {
                            int fails = _healthBackoff.TryGetValue(serial, out var prev) ? prev.Failures + 1 : 1;
                            var wait  = TimeSpan.FromSeconds(Math.Min(15, 1 << Math.Min(fails, 4)));
                            _healthBackoff[serial] = (fails, DateTimeOffset.UtcNow + wait);
                            return false;
                        }
                    }

                    _healthBackoff.TryRemove(serial, out _);
                }
            }
            else
            {
                _healthBackoff.TryRemove(serial, out _);
            }

            return true;
        }

        // 1. lock first, repair second
        _killSwitch.Engage(serial, KillReason.ProxyDisconnected);
        _log.LogWarning("[{S}] adb reverse mapping LOST for phone port(s) {Ports} — Kill-Switch ENGAGED, repairing.",
            serial, string.Join(",", missing));

        if (_reverseBackoff.TryGetValue(serial, out var b) && DateTimeOffset.UtcNow < b.NextTry)
            return false;

        // 2. re-create mappings
        bool allOk = true;
        foreach (int phonePort in missing)
            allOk &= await adb.SetupReversePortAsync(serial, phonePort, pcPort, ct);

        var after = allOk ? await adb.ListReversePortsAsync(serial, ct) : actual;
        if (!allOk || ReverseTunnelHealth.FindMissing(after, pcPort).Count > 0)
        {
            int fails = _reverseBackoff.TryGetValue(serial, out var prev) ? prev.Failures + 1 : 1;
            var wait  = TimeSpan.FromSeconds(Math.Min(15, 1 << Math.Min(fails, 4)));
            _reverseBackoff[serial] = (fails, DateTimeOffset.UtcNow + wait);
            _log.LogError("[{S}] Reverse mapping repair failed (#{N}) — staying locked, retry in {W}s.", serial, fails, wait.TotalSeconds);
            return false;
        }

        // 3. release only after the network is verified again
        if (_unsafeDirect)
        {
            _killSwitch.Release(serial);
        }
        else
        {
            var res = await _net.ApplyAndVerifyDeviceNetworkAsync(
                serial, forceRotate: false, ct: ct, isBackgroundPoll: false);
            if (!res.Success)
            {
                int fails = _reverseBackoff.TryGetValue(serial, out var prev) ? prev.Failures + 1 : 1;
                var wait  = TimeSpan.FromSeconds(Math.Min(15, 1 << Math.Min(fails, 4)));
                _reverseBackoff[serial] = (fails, DateTimeOffset.UtcNow + wait);
                _log.LogWarning("[{S}] Reverse mapping restored but network re-verification failed: {Msg}", serial, res.Message);
                return false;
            }
        }

        _reverseBackoff.TryRemove(serial, out _);
        _healthBackoff.TryRemove(serial, out _);
        _log.LogInformation("[{S}] Reverse tunnel repaired and network re-verified.", serial);
        return true;
    }

    private void PruneStaleDeviceTracking()
    {
        PruneDisconnected(_reverseBackoff);
        PruneDisconnected(_healthBackoff);
        PruneDisconnected(_probeTicks);
    }

    private static void PruneDisconnected<TValue>(ConcurrentDictionary<string, TValue> map)
    {
        foreach (string serial in map.Keys)
        {
            if (!ReverseTunnelRegistry.TryGetPort(serial, out _))
                map.TryRemove(serial, out _);
        }
    }
}
