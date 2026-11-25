// ===========================================================================
// BoxPhone.Server.Services — PublicShareTunnelService
//
// Zero-Install Public HTTPS Customer Gateway using ONLY Windows's built-in
// Microsoft OpenSSH client (C:\Windows\System32\OpenSSH\ssh.exe):
//   • Tunnels ONLY isolated customer port 127.0.0.1:5216 (Admin Studio on
//     5215/5000 is physically unreachable from the public URL!).
//   • Produces an instant https://*.lhr.life (or *.serveo.net fallback) URL
//     that works on 4G iPhone, Android, Zalo, Messenger, and PC browsers
//     with 0 router port forwarding and 0 third-party software installed.
//   • Tracks live customer WebSocket viewers, live View-Only vs Control
//     permissions, and instant disconnect tokens when a link is locked/revoked.
// ===========================================================================
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Server.Persistence;

namespace BoxPhone.Server.Services;

public sealed partial class PublicShareTunnelService : BackgroundService
{
    private readonly IServiceScopeFactory              _scopeFactory;
    private readonly IWebHostEnvironment               _env;
    private readonly ILogger<PublicShareTunnelService> _log;

    private readonly ConcurrentDictionary<string, bool>                    _allowControlMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int>                     _viewerCounts    = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _kickTokens      = new(StringComparer.OrdinalIgnoreCase);

    private Process?                 _sshProcess;
    private CancellationTokenSource? _restartCts;
    private volatile string          _publicBaseUrl = string.Empty;
    private volatile string          _statusMessage = "Đang khởi tạo cổng HTTPS từ xa…";

    [GeneratedRegex(@"https://[a-zA-Z0-9-]+\.trycloudflare\.com|https://[a-zA-Z0-9-]+\.(?:app\.)?lhr\.life|https://[a-zA-Z0-9-]+\.serveo\.net", RegexOptions.IgnoreCase)]
    private static partial Regex PublicUrlRegex();

    public PublicShareTunnelService(
        IServiceScopeFactory              scopeFactory,
        IWebHostEnvironment               env,
        ILogger<PublicShareTunnelService> log)
    {
        _scopeFactory = scopeFactory;
        _env          = env;
        _log          = log;
    }

    public string PublicBaseUrl => _publicBaseUrl;
    public bool   IsOnline      => !string.IsNullOrEmpty(_publicBaseUrl);
    public string StatusMessage => _statusMessage;

    // -------------------------------------------------------------------------
    // Live Permission, Viewer Count & Instant Revoke State
    // -------------------------------------------------------------------------

    public void SyncSharePermission(string shareId, bool isActive, bool isExpired, bool allowControl)
    {
        if (!isActive || isExpired)
        {
            _allowControlMap[shareId] = false;
            DisconnectAllViewers(shareId);
        }
        else
        {
            _allowControlMap[shareId] = allowControl;
        }
    }

    public bool IsControlAllowed(string shareId)
        => _allowControlMap.TryGetValue(shareId, out bool ok) && ok;

    public int GetViewerCount(string shareId)
        => _viewerCounts.TryGetValue(shareId, out int c) ? Math.Max(0, c) : 0;

    public int GetTotalViewerCount()
        => _viewerCounts.Values.Sum(v => Math.Max(0, v));

    public CancellationToken RegisterViewerConnection(string shareId, bool initialAllowControl)
    {
        _allowControlMap.TryAdd(shareId, initialAllowControl);
        _viewerCounts.AddOrUpdate(shareId, 1, (_, prev) => Math.Max(0, prev) + 1);
        var cts = _kickTokens.GetOrAdd(shareId, _ => new CancellationTokenSource());
        if (cts.IsCancellationRequested)
        {
            var fresh = new CancellationTokenSource();
            _kickTokens[shareId] = fresh;
            return fresh.Token;
        }
        return cts.Token;
    }

    public void UnregisterViewerConnection(string shareId)
    {
        _viewerCounts.AddOrUpdate(shareId, 0, (_, prev) => Math.Max(0, prev - 1));
    }

    public void DisconnectAllViewers(string shareId)
    {
        if (_kickTokens.TryRemove(shareId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    public void TriggerReconnect()
    {
        try { _restartCts?.Cancel(); } catch { }
    }

    // -------------------------------------------------------------------------
    // Background Native Windows OpenSSH Reverse Tunnel Loop
    // -------------------------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await HydratePermissionsFromDbAsync(stoppingToken);

        string? cfExe  = ResolveCloudflaredPath();
        string? sshExe = ResolveWindowsSshPath();
        if (cfExe is null && sshExe is null)
        {
            _statusMessage = "Không tìm thấy công cụ mở cổng HTTPS.";
            return;
        }

        int providerAttempt = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            _restartCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

            try
            {
                // Prefer Cloudflare Vietnam Edge (HAN/SGN ~12ms QUIC/HTTP2) whenever available!
                if (cfExe is not null && providerAttempt % 4 != 3)
                {
                    await RunCloudflareEdgeAsync(cfExe, _restartCts.Token);
                }
                else if (sshExe is not null)
                {
                    bool useServeo = (providerAttempt % 2 == 1);
                    await RunTunnelOnceAsync(sshExe, useServeo, _restartCts.Token);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[PublicTunnel] Tunnel session ended — reconnecting...");
            }

            providerAttempt++;
            if (!stoppingToken.IsCancellationRequested)
            {
                _statusMessage = "Đang tự động nối lại cổng HTTPS tốc độ cao…";
                try { await Task.Delay(1_500, stoppingToken); } catch { break; }
            }
        }
    }

    private async Task HydratePermissionsFromDbAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db   = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var rows = await db.ShareLinks.AsNoTracking().ToListAsync(ct);
            var now  = DateTimeOffset.UtcNow;
            foreach (var r in rows)
            {
                bool expired = r.ExpiresUtc.HasValue && r.ExpiresUtc.Value <= now;
                _allowControlMap[r.Id] = r.IsActive && !expired && r.AllowControl;
            }
        }
        catch { }
    }

    private async Task RunTunnelOnceAsync(string sshExe, bool useServeo, CancellationToken ct)
    {
        string targetHost = useServeo ? "serveo.net" : "nokey@localhost.run";
        string args =
            $"-T -n -o PubkeyAuthentication=no -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL " +
            $"-o ExitOnForwardFailure=yes -o ServerAliveInterval=20 -o ServerAliveCountMax=3 " +
            $"-R 80:127.0.0.1:5216 {targetHost}";

        var psi = new ProcessStartInfo
        {
            FileName               = sshExe,
            Arguments              = args,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _sshProcess = proc;
        proc.Start();

        void ScanLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var m = PublicUrlRegex().Match(line);
            if (m.Success)
            {
                string url = m.Value.TrimEnd('/');
                if (!string.Equals(_publicBaseUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    _publicBaseUrl = url;
                    _statusMessage = $"Đang hoạt động ({url})";
                    _log.LogInformation("[PublicTunnel] Public Customer HTTPS Gateway READY: {Url} -> 127.0.0.1:5216", url);
                }
            }
        }

        proc.OutputDataReceived += (_, e) => ScanLine(e.Data);
        proc.ErrorDataReceived  += (_, e) => ScanLine(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            _sshProcess = null;
        }
    }

    private async Task RunCloudflareEdgeAsync(string cfExe, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = cfExe,
            Arguments              = "tunnel --url http://127.0.0.1:5216 --no-autoupdate",
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _sshProcess = proc;
        proc.Start();

        void ScanLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var m = PublicUrlRegex().Match(line);
            if (m.Success)
            {
                string url = m.Value.TrimEnd('/');
                if (!string.Equals(_publicBaseUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    _publicBaseUrl = url;
                    _statusMessage = $"Tốc độ cao VN ({url})";
                    _log.LogInformation("[PublicTunnel] Cloudflare VN Edge READY: {Url} -> 127.0.0.1:5216", url);
                }
            }
        }

        proc.OutputDataReceived += (_, e) => ScanLine(e.Data);
        proc.ErrorDataReceived  += (_, e) => ScanLine(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            _sshProcess = null;
        }
    }

    private static string? ResolveCloudflaredPath()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "cloudflared", "cloudflared.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "cloudflared", "cloudflared.exe")
        ];
        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return null;
    }

    private static string? ResolveWindowsSshPath()
    {
        string sysSsh = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "OpenSSH", "ssh.exe");
        if (File.Exists(sysSsh)) return sysSsh;
        return "ssh.exe";
    }

    private async Task<string?> EnsureLocalTunnelKeyAsync(string sshExe, CancellationToken ct)
    {
        try
        {
            string keyPath = Path.Combine(_env.ContentRootPath, "boxphone_tunnel_ed25519");
            if (File.Exists(keyPath)) return keyPath;

            string keygen = Path.Combine(Path.GetDirectoryName(sshExe) ?? string.Empty, "ssh-keygen.exe");
            if (!File.Exists(keygen)) return null;

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName        = keygen,
                Arguments       = $"-t ed25519 -f \"{keyPath}\" -N \"\" -q",
                UseShellExecute = false,
                CreateNoWindow  = true
            });
            if (p is not null) await p.WaitForExitAsync(ct);
            return File.Exists(keyPath) ? keyPath : null;
        }
        catch
        {
            return null;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_sshProcess is { HasExited: false } p)
                p.Kill(entireProcessTree: true);
        }
        catch { }
        await base.StopAsync(cancellationToken);
    }
}
