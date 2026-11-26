// ===========================================================================
// BoxPhone.Transport.Bootstrapping — Root TProxy Bootstrapper
// Production-grade network isolation using kernel iptables TPROXY.
// ===========================================================================
using BoxPhone.Shared.Abstractions;
using BoxPhone.Transport.Adb;
using Microsoft.Extensions.Logging;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BoxPhone.Tests")]

namespace BoxPhone.Transport.Bootstrapping;

/// <summary>
/// Bootstraps network via iptables TPROXY redirect on rooted Android devices.
/// Does NOT use VpnService, does NOT install APK, does NOT create tun0 interface.
/// Requires: root access (KernelSU, APatch, Magisk), sing-box or hev-socks5-tunnel binary.
/// </summary>
public sealed class RootTProxyBootstrapper : IDeviceNetworkBootstrapper
{
    private readonly AdbSmartSocketClient _adb;
    private readonly ILogger _log;
    private const string BinaryPath = "/data/local/tmp/bp_socks5_tunnel";
    private const string ReadyMarker = "/data/local/tmp/.bp_tproxy_v1";

    public string StrategyName => "RootTProxy";

    public RootTProxyBootstrapper(AdbSmartSocketClient adb, ILogger log)
    {
        _adb = adb;
        _log = log;
    }

    public async ValueTask<bool> EnsureTunnelAsync(string serial, CancellationToken ct = default)
    {
        // 1. Disable WiFi and mobile data
        await _adb.ShellCommandAsync(serial,
            "svc wifi disable; svc data disable; settings put global http_proxy :0", ct);

        // 2. Check if TProxy is already active
        string check = await _adb.ShellCommandAsync(serial,
            $"[ -f {ReadyMarker} ] && iptables -t mangle -L BP_TPROXY 2>/dev/null | grep -q TPROXY && echo BP_TPROXY_ACTIVE", ct);
        if (check.Contains("BP_TPROXY_ACTIVE", StringComparison.Ordinal))
        {
            _log.LogDebug("[{S}] TProxy already active, skipping setup.", serial);
            return true;
        }

        // 3. Check root access
        string whoami = await _adb.ShellCommandAsync(serial, "su -c 'whoami' 2>/dev/null || echo NO_ROOT", ct);
        if (!whoami.Contains("root", StringComparison.OrdinalIgnoreCase))
        {
            _log.LogWarning("[{S}] Root access not available — cannot use TProxy strategy.", serial);
            return false;
        }

        // 4. Push hev-socks5-tunnel binary if not present
        string binaryCheck = await _adb.ShellCommandAsync(serial,
            $"[ -x {BinaryPath} ] && echo BINARY_EXISTS", ct);
        if (!binaryCheck.Contains("BINARY_EXISTS", StringComparison.Ordinal))
        {
            // Look for bundled binary
            string[] candidates = [
                Path.Combine(AppContext.BaseDirectory, "tools", "hev-socks5-tunnel"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "hev-socks5-tunnel")
            ];
            string? binaryFile = candidates.FirstOrDefault(File.Exists);
            if (binaryFile is null)
            {
                _log.LogWarning("[{S}] hev-socks5-tunnel binary not found in tools/.", serial);
                return false;
            }
            byte[] binaryBytes = await File.ReadAllBytesAsync(binaryFile, ct);
            await _adb.PushFileAsync(serial, binaryBytes, BinaryPath, 0x1ED, ct); // 0755
            await _adb.ShellCommandAsync(serial, $"chmod 755 {BinaryPath}", ct);
        }

        // 5. Write config and start tunnel + iptables TPROXY
        string config = """
        [Main]
        log-level = warn
        
        [Socks5]
        port = 10800
        address = 127.0.0.1
        udp = tcp
        
        [DNS]
        port = 10853
        address = 127.0.0.1
        """;
        string configPath = "/data/local/tmp/bp_tunnel.yml";
        byte[] configBytes = System.Text.Encoding.UTF8.GetBytes(config);
        await _adb.PushFileAsync(serial, configBytes, configPath, 0x1A4, ct);

        string setupScript = $"""
        su -c '
        # Kill existing instance
        pkill -f {BinaryPath} 2>/dev/null
        sleep 0.2
        
        # Start tunnel daemon
        nohup {BinaryPath} {configPath} >/dev/null 2>&1 &
        sleep 0.5
        
        # Setup iptables TPROXY rules
        iptables -t mangle -N BP_TPROXY 2>/dev/null
        iptables -t mangle -F BP_TPROXY
        iptables -t mangle -A BP_TPROXY -d 127.0.0.0/8 -j RETURN
        iptables -t mangle -A BP_TPROXY -d 10.0.0.0/8 -j RETURN
        iptables -t mangle -A BP_TPROXY -d 192.168.0.0/16 -j RETURN
        iptables -t mangle -A BP_TPROXY -p tcp -j TPROXY --on-port 10800 --tproxy-mark 0x1/0x1
        iptables -t mangle -A BP_TPROXY -p udp -j TPROXY --on-port 10800 --tproxy-mark 0x1/0x1
        
        # Apply to PREROUTING
        iptables -t mangle -D PREROUTING -j BP_TPROXY 2>/dev/null
        iptables -t mangle -A PREROUTING -j BP_TPROXY
        
        # Policy routing for TPROXY
        ip rule del fwmark 0x1 lookup 100 2>/dev/null
        ip rule add fwmark 0x1 lookup 100
        ip route replace local default dev lo table 100
        
        # Mark ready
        touch {ReadyMarker}
        echo TPROXY_SETUP_DONE
        '
        """;
        string result = await _adb.ShellCommandAsync(serial, setupScript, ct);
        bool success = result.Contains("TPROXY_SETUP_DONE", StringComparison.Ordinal);

        if (success)
            _log.LogInformation("[{S}] Root TProxy tunnel active (iptables TPROXY → 127.0.0.1:10800).", serial);
        else
            _log.LogWarning("[{S}] TProxy setup did not complete successfully.", serial);

        return success;
    }
}
