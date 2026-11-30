using System.Text.RegularExpressions;
using BoxPhone.Application.Services;

namespace BoxPhone.Application.SessionReset;

internal sealed class AdbSessionResetHardwareOperations(
    PcUsbNetworkCoordinator netCoordinator,
    IConfiguration?         config) : ISessionResetHardwareOperations
{
    public async ValueTask<string> ExecuteShellAsync(string serial, string command, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb
            ?? throw new InvalidOperationException("ADB kết nối thiết bị chưa sẵn sàng.");

        if (command.Contains("pm install-commit", StringComparison.Ordinal))
        {
            await adb.ShellCommandAsync(
                serial,
                "settings put global development_settings_enabled 1 2>/dev/null || true; " +
                "setprop persist.security.adbinstall 1 2>/dev/null || true",
                ct);

            using var dialogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var dialogTask = Task.Run(async () =>
            {
                try
                {
                    for (int i = 0; i < 6 && !dialogCts.Token.IsCancellationRequested; i++)
                    {
                        await Task.Delay(1500, dialogCts.Token);
                        string xml = await adb.ShellCommandAsync(
                            serial,
                            "rm -f /data/local/tmp/bp_miui_inst.xml; " +
                            "(uiautomator dump --compressed /data/local/tmp/bp_miui_inst.xml >/dev/null 2>&1 || " +
                            "uiautomator dump /data/local/tmp/bp_miui_inst.xml >/dev/null 2>&1) && " +
                            "cat /data/local/tmp/bp_miui_inst.xml",
                            dialogCts.Token);
                        if (string.IsNullOrEmpty(xml)) continue;

                        var btnMatch = Regex.Match(
                            xml,
                            @"(?:resource-id=""android:id/button2""|text=""(?:Install|Cài đặt|Tiếp tục|Accept)"")[^>]*bounds=""\[(\d+),(\d+)\]\[(\d+),(\d+)\]""",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (btnMatch.Success)
                        {
                            int bx = (int.Parse(btnMatch.Groups[1].Value) + int.Parse(btnMatch.Groups[3].Value)) / 2;
                            int by = (int.Parse(btnMatch.Groups[2].Value) + int.Parse(btnMatch.Groups[4].Value)) / 2;
                            await adb.ShellCommandAsync(serial, $"input tap {bx} {by}", dialogCts.Token);
                        }
                    }
                }
                catch { }
            }, dialogCts.Token);

            try
            {
                return await adb.ShellCommandAsync(serial, command, ct);
            }
            finally
            {
                await dialogCts.CancelAsync();
                try { await dialogTask; } catch { }
                try
                {
                    await adb.ShellCommandAsync(
                        serial,
                        "rm -f /data/local/tmp/bp_miui_inst.xml; settings put global development_settings_enabled 0 2>/dev/null || true",
                        CancellationToken.None);
                }
                catch { }
            }
        }

        return await adb.ShellCommandAsync(serial, command, ct);
    }

    public ValueTask PushFileAsync(string serial, string remotePath, byte[] data, string unixOctalMode, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb
            ?? throw new InvalidOperationException("ADB kết nối thiết bị chưa sẵn sàng.");
        int permissions = Convert.ToInt32(string.IsNullOrWhiteSpace(unixOctalMode) ? "0644" : unixOctalMode, 8);
        return adb.PushFileAsync(serial, data, remotePath, permissions, ct);
    }

    public Task<bool> EnsureUsbTunnelAsync(string serial, CancellationToken ct)
    {
        var adb = ScrcpyControlRegistry.SharedAdb;
        if (adb is null) return Task.FromResult(false);
        return netCoordinator.EnsureUsbCableTunnelAsync(adb, serial, ct);
    }

    public IReadOnlyList<(string FileName, byte[] Bytes)> ResolvePackageApks(string packageName)
    {
        string safePkg = SanitizePackageName(packageName);
        if (string.IsNullOrWhiteSpace(safePkg))
            return Array.Empty<(string, byte[])>();

        foreach (string root in EnumerateApkRoots(config))
        {
            string fullRoot = Path.GetFullPath(root);
            string pkgDir   = Path.GetFullPath(Path.Combine(fullRoot, safePkg));
            if (!pkgDir.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            if (Directory.Exists(pkgDir))
            {
                var files = Directory.GetFiles(pkgDir, "*.apk", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => Path.GetFileName(f).StartsWith("base", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(f => (Path.GetFileName(f), File.ReadAllBytes(f)))
                    .Where(x => x.Item2.Length > 0)
                    .ToList();
                if (files.Count > 0) return files;
            }

            string singleApk = Path.GetFullPath(Path.Combine(fullRoot, $"{safePkg}.apk"));
            if (singleApk.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(singleApk))
            {
                byte[] bytes = File.ReadAllBytes(singleApk);
                if (bytes.Length > 0)
                    return [("base.apk", bytes)];
            }
        }

        return Array.Empty<(string, byte[])>();
    }

    public long GetDecoderFrameCount(string serial)
        => DecoderRegistry.TryGet(serial, out var decoder) && decoder is not null
            ? decoder.DecodedFrameCount
            : 0L;

    public Task<double?> MeasureFrameColorStdDevAsync(string serial, CancellationToken ct)
        => MeasureFreshFrameColorStdDevAsync(serial, baselineFrameCount: null, ct);

    public async Task<double?> MeasureFreshFrameColorStdDevAsync(
        string serial, long? baselineFrameCount, CancellationToken ct)
    {
        if (DecoderRegistry.TryGet(serial, out var decoder) &&
            decoder is not null &&
            decoder.DecodePolicy != VideoDecodePolicy.Paused &&
            baselineFrameCount.HasValue &&
            decoder.DecodedFrameCount > baselineFrameCount.Value)
        {
            double? decodedStdDev = decoder.TryComputeLatestFrameColorStdDev();
            if (decodedStdDev.HasValue)
                return decodedStdDev.Value;
        }

        if (ScrcpyControlRegistry.SharedAdb is { } adb)
        {
            try
            {
                using var capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                capCts.CancelAfter(8_000);
                byte[] png = await adb.ExecBinaryCommandAsync(serial, "screencap -p", capCts.Token);
                return H264FrameDecoder.ComputeImageColorStdDev(png);
            }
            catch { }
        }

        return null;
    }

    internal static IEnumerable<string> EnumerateApkRoots(IConfiguration? config)
    {
        string? configured = config?["BoxPhone:ApkRepositoryPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            yield return configured;

        yield return Path.Combine(Directory.GetCurrentDirectory(), "tools", "apks");
        yield return Path.Combine(AppContext.BaseDirectory, "tools", "apks");

        var parent = Directory.GetParent(Directory.GetCurrentDirectory())?.Parent;
        if (parent is not null)
            yield return Path.Combine(parent.FullName, "tools", "apks");
    }

    private static readonly Regex StrictPackageRegex = new(
        @"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string SanitizePackageName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        return StrictPackageRegex.IsMatch(trimmed) ? trimmed : string.Empty;
    }
}
