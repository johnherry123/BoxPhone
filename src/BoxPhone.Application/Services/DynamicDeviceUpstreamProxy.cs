// ===========================================================================
// BoxPhone.Server.Services — DynamicDeviceUpstreamProxy & Factory
// ===========================================================================
using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Networking.Upstream;
using BoxPhone.Infrastructure.Persistence;

namespace BoxPhone.Application.Services;

/// <summary>
/// Strict Zero-Leak per-device <see cref="IUpstreamProxy"/> backed by SQLite.
/// NEVER falls back to the PC's raw WAN IP. If no Proxy is assigned to the device,
/// throws an explicit <see cref="SocketException"/> so 0 bytes can ever exit via the PC's real IP.
/// </summary>
public sealed class DynamicDeviceUpstreamProxy : IUpstreamProxy
{
    private static readonly ConcurrentDictionary<string, (string Key, IUpstreamProxy Proxy)> SharedProxyRegistry
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock RegistryLock = new();

    private readonly string                              _serial;
    private readonly IServiceScopeFactory                _scopeFactory;
    private readonly ILoggerFactory                      _loggerFactory;
    private readonly ILogger<DynamicDeviceUpstreamProxy> _log;
    private volatile ProxyType                           _lastKnownType = ProxyType.ExternalSocks5;
    private volatile bool                                _typeResolved;
    private int                                          _criticalSectionPinCount;

    public bool IsPinned => Volatile.Read(ref _criticalSectionPinCount) > 0;

    /// <summary>
    /// Pins the active proxy IP during critical workflow steps (e.g. Shopee checkout)
    /// so <see cref="ProxyAutoRotationService"/> defers IP rotation until disposed.
    /// </summary>
    public IDisposable PinForCriticalWorkflow()
    {
        Interlocked.Increment(ref _criticalSectionPinCount);
        return new PinLease(() => Interlocked.Decrement(ref _criticalSectionPinCount));
    }

    private sealed class PinLease(Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose(); }
    }

    public DynamicDeviceUpstreamProxy(
        string               serial,
        IServiceScopeFactory scopeFactory,
        ILoggerFactory       loggerFactory)
    {
        _serial        = serial;
        _scopeFactory  = scopeFactory;
        _loggerFactory = loggerFactory;
        _log           = loggerFactory.CreateLogger<DynamicDeviceUpstreamProxy>();
    }

    public ProxyType Type => _typeResolved ? _lastKnownType : (ResolveCurrent()?.Type ?? ProxyType.ExternalSocks5);
    public string    LocalBindIp   => "127.0.0.1";
    public int       LocalBindPort => 0;

    public ValueTask<Socket> ConnectUpstreamAsync(string targetHost, int targetPort, CancellationToken ct)
    {
        var proxy = ResolveCurrent();
        if (proxy is null)
            throw new SocketException((int)SocketError.NetworkUnreachable,
                $"[{_serial}] Zero-Leak Lock: Chưa gắn Proxy Fake IP — đã chặn để không lộ IP máy tính!");
        return proxy.ConnectUpstreamAsync(targetHost, targetPort, ct);
    }

    public ValueTask<IpRotationResult> RotateIpAsync(CancellationToken ct = default)
    {
        var proxy = ResolveCurrent();
        if (proxy is null)
            return ValueTask.FromResult(new IpRotationResult(
                false, string.Empty, string.Empty, string.Empty, string.Empty, false, 0, string.Empty,
                "Chưa gắn Proxy riêng — Vui lòng nạp Proxy để đổi IP!"));
        return proxy.RotateIpAsync(ct);
    }

    public ValueTask<string> GetCurrentPublicIpAsync(CancellationToken ct = default)
    {
        var proxy = ResolveCurrent();
        if (proxy is null) return ValueTask.FromResult(string.Empty);
        return proxy.GetCurrentPublicIpAsync(ct);
    }

    private IUpstreamProxy? ResolveCurrent()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db  = scope.ServiceProvider.GetRequiredService<BoxPhoneDbContext>();
            var dev = db.Devices.AsNoTracking().FirstOrDefault(d => d.Serial == _serial);
            string? proxyId = dev?.AssignedProxyId ?? dev?.ProxyProfileId;

            if (!string.IsNullOrWhiteSpace(proxyId))
            {
                var p = db.ProxyProfiles.AsNoTracking().FirstOrDefault(x => x.Id == proxyId);
                if (p is not null)
                {
                    if (string.Equals(p.Type, "DirectPc", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.Type, "pc-direct", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"[{_serial}] DirectPcUpstreamProxy bị cấm dùng làm cấu hình Proxy thiết bị!");
                    }

                    string key = $"{p.Id}|{p.Type}|{p.Host}|{p.Port}|{p.Username}|{p.Password}|{p.RotationUrl}|{p.ResetLinkUrl}|{p.LocalNicIp}";
                    lock (RegistryLock)
                    {
                        if (SharedProxyRegistry.TryGetValue(_serial, out var cached) && cached.Key == key)
                        {
                            _lastKnownType = cached.Proxy.Type;
                            _typeResolved  = true;
                            return cached.Proxy;
                        }
                    }

                    IUpstreamProxy built;
                    if (string.Equals(p.Type, "PcVpnAdapter", StringComparison.OrdinalIgnoreCase))
                    {
                        string adapterName = !string.IsNullOrWhiteSpace(p.LocalNicIp) ? p.LocalNicIp : p.Host;
                        built = new PcVpnAdapterUpstream(
                            new PcVpnAdapterOptions(adapterName),
                            _loggerFactory.CreateLogger<PcVpnAdapterUpstream>());
                    }
                    else if (string.Equals(p.Type, "DcomHiLink", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(p.LocalNicIp))
                    {
                        built = new DcomHiLinkProxy(
                            _loggerFactory.CreateLogger<DcomHiLinkProxy>(),
                            new DcomHiLinkOptions(p.LocalNicIp));
                    }
                    else
                    {
                        bool preferHttp = string.Equals(p.Type, "ExternalHttp", StringComparison.OrdinalIgnoreCase);
                        string plainPassword = ProxySecretProtector.Unprotect(p.Password);
                        var opts = new ExternalSocks5Options(
                            p.Host,
                            p.Port,
                            p.Username ?? string.Empty,
                            plainPassword,
                            p.RotationUrl ?? p.ResetLinkUrl ?? string.Empty,
                            RotationWaitMs: 3_000,
                            MaxRotationRetries: 4,
                            RotationStabilizationMs: 2_000);
                        built = new SmartAutoUpstreamProxy(_loggerFactory, opts, preferHttp);
                    }

                    IAsyncDisposable? toDispose = null;
                    lock (RegistryLock)
                    {
                        if (SharedProxyRegistry.TryGetValue(_serial, out var existing) && existing.Key == key)
                        {
                            if (built is IAsyncDisposable unused) _ = unused.DisposeAsync();
                            _lastKnownType = existing.Proxy.Type;
                            _typeResolved  = true;
                            return existing.Proxy;
                        }

                        if (SharedProxyRegistry.TryGetValue(_serial, out var oldEntry) &&
                            !ReferenceEquals(oldEntry.Proxy, built) &&
                            oldEntry.Proxy is IAsyncDisposable oldDisp)
                        {
                            toDispose = oldDisp;
                        }

                        SharedProxyRegistry[_serial] = (key, built);
                    }

                    if (toDispose is not null) _ = toDispose.DisposeAsync();
                    _lastKnownType = built.Type;
                    _typeResolved  = true;
                    return built;
                }
            }

            IAsyncDisposable? evictedDisp = null;
            lock (RegistryLock)
            {
                if (SharedProxyRegistry.TryRemove(_serial, out var evicted) && evicted.Proxy is IAsyncDisposable d)
                    evictedDisp = d;
            }
            if (evictedDisp is not null) _ = evictedDisp.DisposeAsync();
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[{S}] Proxy resolution warning.", _serial);
        }

        return null;
    }
}

/// <summary>
/// Singleton registry that reuses per-device <see cref="DynamicDeviceUpstreamProxy"/> instances across calls.
/// </summary>
public sealed class DatabaseUpstreamProxyFactory(
    IServiceScopeFactory scopeFactory,
    ILoggerFactory       loggerFactory) : IUpstreamProxyFactory
{
    private readonly ConcurrentDictionary<string, DynamicDeviceUpstreamProxy> _wrappers
        = new(StringComparer.OrdinalIgnoreCase);

    public IUpstreamProxy Create(string deviceSerial)
        => _wrappers.GetOrAdd(
            deviceSerial,
            s => new DynamicDeviceUpstreamProxy(s, scopeFactory, loggerFactory));
}
