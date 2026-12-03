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
using BoxPhone.Infrastructure.Persistence;

namespace BoxPhone.Application.Services;

public sealed partial class PublicShareTunnelService : BackgroundService
{
    private readonly IServiceScopeFactory              _scopeFactory;
    private readonly ILogger<PublicShareTunnelService> _log;

    private sealed record SharePermissionState(bool IsActive, bool AllowControl, DateTimeOffset? ExpiresUtc);

    private sealed class KickEntry
    {
        public CancellationTokenSource Cts { get; } = new();
        public int RefCount;
        public bool Retired;
    }

    private readonly ConcurrentDictionary<string, SharePermissionState> _shareStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int>                  _viewerCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _serialViewerCounts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset>       _recentDeviceControlUtc =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KickEntry>                      _kickEntries  = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock                                               _kickLock     = new();
    private readonly Lock                                               _procLock     = new();

    private Process?                 _sshProcess;
    private CancellationTokenSource? _restartCts;
    private volatile string          _publicBaseUrl = string.Empty;
    private volatile string          _statusMessage = "Đang khởi tạo cổng HTTPS từ xa…";

    [GeneratedRegex(@"https://[a-zA-Z0-9-]+\.trycloudflare\.com|https://[a-zA-Z0-9-]+\.(?:app\.)?lhr\.life|https://[a-zA-Z0-9-]+\.serveo\.net", RegexOptions.IgnoreCase)]
    private static partial Regex PublicUrlRegex();

    public PublicShareTunnelService(
        IServiceScopeFactory              scopeFactory,
        ILogger<PublicShareTunnelService> log)
    {
        _scopeFactory = scopeFactory;
        _log          = log;
    }

    public string PublicBaseUrl => _publicBaseUrl;
    public bool   IsOnline      => !string.IsNullOrEmpty(_publicBaseUrl);
    public string StatusMessage => _statusMessage;

    // -------------------------------------------------------------------------
    // Live Permission, Viewer Count & Instant Revoke State
    // -------------------------------------------------------------------------

    public void SyncSharePermission(
        string shareId,
        bool isActive,
        bool isExpired,
        bool allowControl,
        DateTimeOffset? expiresUtc = null)
    {
        bool effectiveExpired = isExpired || (expiresUtc.HasValue && expiresUtc.Value <= DateTimeOffset.UtcNow);
        if (!isActive || effectiveExpired)
        {
            _shareStates[shareId] = new SharePermissionState(false, false, expiresUtc);
            DisconnectAllViewers(shareId);
        }
        else
        {
            _shareStates[shareId] = new SharePermissionState(true, allowControl, expiresUtc);
        }
    }

    public bool IsControlAllowed(string shareId)
    {
        if (!_shareStates.TryGetValue(shareId, out var state)) return false;
        if (!state.IsActive || !state.AllowControl) return false;
        if (state.ExpiresUtc.HasValue && state.ExpiresUtc.Value <= DateTimeOffset.UtcNow)
        {
            _shareStates[shareId] = state with { IsActive = false, AllowControl = false };
            DisconnectAllViewers(shareId);
            return false;
        }
        return true;
    }

    public int GetViewerCount(string shareId)
        => _viewerCounts.TryGetValue(shareId, out int c) ? Math.Max(0, c) : 0;

    public int GetTotalViewerCount()
        => _viewerCounts.Values.Sum(v => Math.Max(0, v));

    public CancellationToken RegisterViewerConnection(string shareId, bool initialAllowControl, string? serial = null)
    {
        _shareStates.TryAdd(shareId, new SharePermissionState(true, initialAllowControl, null));
        _viewerCounts.AddOrUpdate(shareId, 1, (_, prev) => Math.Max(0, prev) + 1);
        if (!string.IsNullOrWhiteSpace(serial))
        {
            var perShare = _serialViewerCounts.GetOrAdd(serial.Trim(), _ => new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase));
            perShare.AddOrUpdate(shareId, 1, (_, prev) => Math.Max(0, prev) + 1);
        }

        lock (_kickLock)
        {
            if (!_kickEntries.TryGetValue(shareId, out var entry) || entry.Retired || entry.Cts.IsCancellationRequested)
            {
                entry = new KickEntry();
                _kickEntries[shareId] = entry;
            }
            entry.RefCount++;
            return entry.Cts.Token;
        }
    }

    public void UnregisterViewerConnection(string shareId, string? serial = null)
    {
        _viewerCounts.AddOrUpdate(shareId, 0, (_, prev) => Math.Max(0, prev - 1));
        if (!string.IsNullOrWhiteSpace(serial) && _serialViewerCounts.TryGetValue(serial.Trim(), out var perShare))
        {
            perShare.AddOrUpdate(shareId, 0, (_, prev) => Math.Max(0, prev - 1));
        }

        lock (_kickLock)
        {
            if (_kickEntries.TryGetValue(shareId, out var entry))
            {
                entry.RefCount = Math.Max(0, entry.RefCount - 1);
                if (entry.Retired && entry.RefCount == 0)
                {
                    _kickEntries.Remove(shareId);
                    try { entry.Cts.Dispose(); } catch { }
                }
            }
        }
    }

    public void MarkDeviceCustomerActivity(string shareId, string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        if (_shareStates.TryGetValue(shareId, out var st) && (!st.IsActive || !st.AllowControl))
            return;

        _recentDeviceControlUtc[serial.Trim()] = DateTimeOffset.UtcNow;
    }

    public bool IsDeviceInActiveCustomerControl(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        string clean = serial.Trim();

        if (_serialViewerCounts.TryGetValue(clean, out var perShare))
        {
            foreach (var kv in perShare)
            {
                if (kv.Value > 0 && IsControlAllowed(kv.Key))
                    return true;
            }
        }

        if (_recentDeviceControlUtc.TryGetValue(clean, out var lastUtc) &&
            (DateTimeOffset.UtcNow - lastUtc) <= TimeSpan.FromSeconds(90))
        {
            return true;
        }

        return false;
    }

    public void DisconnectAllViewers(string shareId)
    {
        KickEntry? toCancel = null;
        lock (_kickLock)
        {
            if (_kickEntries.TryGetValue(shareId, out var entry))
            {
                entry.Retired = true;
                if (entry.RefCount == 0)
                    _kickEntries.Remove(shareId);
                toCancel = entry;
            }
        }

        if (toCancel is not null)
        {
            try { toCancel.Cts.Cancel(); } catch { }
            if (toCancel.RefCount == 0)
            {
                try { toCancel.Cts.Dispose(); } catch { }
            }
        }
    }

    public void TriggerReconnect()
    {
        lock (_procLock)
        {
            try { _restartCts?.Cancel(); } catch { }
            try
            {
                if (_sshProcess is { HasExited: false } proc)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Background Native Windows OpenSSH Reverse Tunnel Loop
    // -------------------------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await HydratePermissionsFromDbAsync(stoppingToken);

        var expiryLoopTask = EnforceExpiredSharesLoopAsync(stoppingToken);

        string? cfExe  = ResolveCloudflaredPath();
        string? sshExe = ResolveWindowsSshPath();
        if (cfExe is null && sshExe is null)
        {
            _statusMessage = "Không tìm thấy công cụ mở cổng HTTPS.";
            return;
        }

        int providerAttempt = 0;
        int sshAttempt      = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            using var restartCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_procLock) { _restartCts = restartCts; }

            try
            {
                // Prefer Cloudflare Vietnam Edge (HAN/SGN ~12ms QUIC/HTTP2) whenever available!
                if (cfExe is not null && (sshExe is null || providerAttempt % 4 != 3))
                {
                    await RunCloudflareEdgeAsync(cfExe, restartCts.Token);
                }
                else if (sshExe is not null)
                {
                    bool useServeo = (sshAttempt++ % 2 == 1);
                    await RunTunnelOnceAsync(sshExe, useServeo, restartCts.Token);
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
            finally
            {
                lock (_procLock)
                {
                    if (ReferenceEquals(_restartCts, restartCts))
                        _restartCts = null;
                }
                _publicBaseUrl = string.Empty;
            }

            providerAttempt++;
            if (!stoppingToken.IsCancellationRequested)
            {
                _statusMessage = "Đang tự động nối lại cổng HTTPS tốc độ cao…";
                try { await Task.Delay(1_500, stoppingToken); } catch { break; }
            }
        }

        try { await expiryLoopTask; } catch { }
    }

    private async Task EnforceExpiredSharesLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var kv in _shareStates)
                {
                    if (kv.Value.IsActive && kv.Value.ExpiresUtc.HasValue && kv.Value.ExpiresUtc.Value <= now)
                    {
                        _shareStates[kv.Key] = kv.Value with { IsActive = false, AllowControl = false };
                        DisconnectAllViewers(kv.Key);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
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
                bool active  = r.IsActive && !expired;
                _shareStates[r.Id] = new SharePermissionState(active, active && r.AllowControl, r.ExpiresUtc);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[PublicTunnel] Failed hydrating share permissions on startup.");
        }
    }

    private Task RunTunnelOnceAsync(string sshExe, bool useServeo, CancellationToken ct)
    {
        string targetHost = useServeo ? "serveo.net" : "nokey@localhost.run";
        string args =
            $"-T -n -o BatchMode=yes -o PubkeyAuthentication=no -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL " +
            $"-o ExitOnForwardFailure=yes -o ServerAliveInterval=20 -o ServerAliveCountMax=3 " +
            $"-R 80:127.0.0.1:5216 {targetHost}";

        return RunProcessTunnelAsync(sshExe, args, "Đang hoạt động", "Public Customer HTTPS Gateway READY", checkTunnelExpired: false, ct);
    }

    private Task RunCloudflareEdgeAsync(string cfExe, CancellationToken ct)
    {
        const string args = "tunnel --url http://127.0.0.1:5216 --edge-ip-version 4 --no-autoupdate";
        return RunProcessTunnelAsync(cfExe, args, "Tốc độ cao VN", "Cloudflare VN Edge READY", checkTunnelExpired: true, ct);
    }

    private async Task RunProcessTunnelAsync(
        string exePath,
        string args,
        string statusPrefix,
        string readyLogTitle,
        bool checkTunnelExpired,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = exePath,
            Arguments              = args,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        lock (_procLock) { _sshProcess = proc; }
        proc.Start();

        void ScanLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            if (checkTunnelExpired && line.Contains("Tunnel not found", StringComparison.OrdinalIgnoreCase))
            {
                _log.LogWarning("[PublicTunnel] Cloudflare Quick Tunnel expired ('Tunnel not found') — rotating tunnel...");
                TriggerReconnect();
                return;
            }
            var m = PublicUrlRegex().Match(line);
            if (m.Success)
            {
                string url = m.Value.TrimEnd('/');
                if (!string.Equals(_publicBaseUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    _publicBaseUrl = url;
                    _statusMessage = $"{statusPrefix} ({url})";
                    _log.LogInformation("[PublicTunnel] {Title}: {Url} -> 127.0.0.1:5216", readyLogTitle, url);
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
            try { proc.CancelOutputRead(); } catch { }
            try { proc.CancelErrorRead(); }  catch { }
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(1000); } catch { }
            }
            lock (_procLock)
            {
                if (ReferenceEquals(_sshProcess, proc))
                    _sshProcess = null;
            }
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

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = Path.Combine(dir, "ssh.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        TriggerReconnect();
        lock (_kickLock)
        {
            foreach (var entry in _kickEntries.Values)
            {
                try { entry.Cts.Cancel(); entry.Cts.Dispose(); } catch { }
            }
            _kickEntries.Clear();
        }
        await base.StopAsync(cancellationToken);
    }
}
