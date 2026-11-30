// ===========================================================================
// BoxPhone.Server.Services - RadioRestoreService
// BoxPhone forces Wi-Fi/mobile data OFF while it manages a phone (zero-leak mode). Nothing used to
// turn them back on, so a stopped/crashed server left the phone with no network. This service gives
// the radios back when the host stops (BoxPhone:RestoreRadiosOnShutdown, default true) and exposes
// the same operation for the API (POST /api/devices/{serial}/restore-radios).
// ===========================================================================
using BoxPhone.Android.Commands;

namespace BoxPhone.Application.Services;

public sealed class RadioRestoreService : IHostedService
{
    private static readonly TimeSpan PerDeviceTimeout = TimeSpan.FromSeconds(5);

    private readonly bool _restoreOnShutdown;
    private readonly ILogger<RadioRestoreService> _log;

    public RadioRestoreService(IConfiguration config, ILogger<RadioRestoreService> log)
    {
        _restoreOnShutdown = config.GetValue("BoxPhone:RestoreRadiosOnShutdown", true);
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_restoreOnShutdown) return;

        var adb = ScrcpyControlRegistry.SharedAdb;
        if (adb is null) return;

        try
        {
            using var listCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            listCts.CancelAfter(PerDeviceTimeout);
            var devices = await adb.GetDeviceListAsync(listCts.Token);
            var ready = devices.Where(d => d.State == "device").Select(d => d.Serial).ToList();
            await Task.WhenAll(ready.Select(serial => RestoreAsync(serial, cancellationToken)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Radio restore on shutdown skipped.");
        }
    }

    /// <summary>Turns Wi-Fi and mobile data back on for one device. Returns false when ADB is unavailable or the call fails.</summary>
    public async Task<bool> RestoreAsync(string serial, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb;
        if (adb is null) return false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PerDeviceTimeout);
        try
        {
            await adb.ShellCommandAsync(serial, RadioCommands.RestoreAll, cts.Token);
            _log.LogInformation("[{S}] Wi-Fi and mobile data restored.", serial);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("[{S}] Radio restore failed: {Msg}", serial, ex.Message);
            return false;
        }
    }
}
