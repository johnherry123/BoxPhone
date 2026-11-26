// ===========================================================================
// BoxPhone.Server.Api — Proxy & Workflow CRUD Endpoints (Minimal API)
//
// Routes:
//   GET    /api/proxies                      – list all proxies
//   POST   /api/proxies                      – create proxy
//   PUT    /api/proxies/{id}                 – update proxy
//   DELETE /api/proxies/{id}                 – delete proxy
//   POST   /api/proxies/{id}/assign/{serial} – assign proxy to device
//
//   GET    /api/workflows                    – list workflows
//   POST   /api/workflows                    – create/upsert workflow
//   DELETE /api/workflows/{id}               – delete workflow
// ===========================================================================
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BoxPhone.Server.Persistence;
using BoxPhone.Server.Persistence.Entities;

namespace BoxPhone.Server.Api;

public static class ProxyEndpoints
{
    public static void MapProxyEndpoints(this IEndpointRouteBuilder app)
    {
        // ---- Proxy CRUD ------------------------------------------------

        var prx = app.MapGroup("/api/proxies").RequireAuthorization();

        prx.MapGet("/", async (BoxPhoneDbContext db, CancellationToken ct) =>
        {
            var proxies = await db.ProxyProfiles.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
            var devices = await db.Devices.AsNoTracking()
                .Where(d => d.AssignedProxyId != null)
                .ToListAsync(ct);
            var ownerByProxy = devices
                .GroupBy(d => d.AssignedProxyId!)
                .ToDictionary(g => g.Key, g => g.First());

            var enriched = proxies.Select(p =>
            {
                ownerByProxy.TryGetValue(p.Id, out var owner);
                return new
                {
                    p.Id,
                    p.Name,
                    p.Type,
                    p.Host,
                    p.Port,
                    p.Username,
                    p.Password,
                    p.ResetLinkUrl,
                    p.RotationUrl,
                    p.ModemGatewayIp,
                    p.LocalNicIp,
                    p.AutoRotateMinutes,
                    p.LastPublicIp,
                    p.LastIsp,
                    p.LastTimezone,
                    p.IsHealthy,
                    p.LastRotatedUtc,
                    p.CreatedUtc,
                    assignedSerial     = owner?.Serial,
                    assignedDeviceName = owner?.DisplayName ?? owner?.Model ?? owner?.Serial
                };
            });
            return Results.Ok(enriched);
        });

        prx.MapGet("/{id}", async (string id, BoxPhoneDbContext db) =>
        {
            var p = await db.ProxyProfiles.FindAsync(id);
            return p is null ? Results.NotFound() : Results.Ok(p);
        });

        prx.MapPost("/", async (
            [FromBody] CreateProxyRequest req,
            BoxPhoneDbContext db) =>
        {
            if (!IsAllowedProxyType(req.Type))
            {
                return Results.BadRequest(new
                {
                    error = "Loại Proxy không hợp lệ. Cấm dùng mạng trực tiếp PC (DirectPc) — chỉ chấp nhận ExternalSocks5, ExternalHttp hoặc DcomHiLink."
                });
            }

            var entity = new ProxyProfileEntity
            {
                Id            = Guid.NewGuid().ToString(),
                Name          = req.Name,
                Type          = req.Type,
                Host          = req.Host,
                Port          = req.Port,
                Username      = req.Username,
                Password      = req.Password,
                ResetLinkUrl  = req.ResetLinkUrl,
                RotationUrl   = req.RotationUrl,
                ModemGatewayIp= req.ModemGatewayIp,
                LocalNicIp    = req.LocalNicIp,
                CreatedUtc    = DateTimeOffset.UtcNow
            };
            db.ProxyProfiles.Add(entity);
            await db.SaveChangesAsync();
            return Results.Created($"/api/proxies/{entity.Id}", entity);
        });

        prx.MapPut("/{id}", async (
            string id,
            [FromBody] UpdateProxyRequest req,
            BoxPhoneDbContext db) =>
        {
            var entity = await db.ProxyProfiles.FindAsync(id);
            if (entity is null) return Results.NotFound();

            entity.Name           = req.Name           ?? entity.Name;
            entity.Host           = req.Host           ?? entity.Host;
            entity.Port           = req.Port           ?? entity.Port;
            entity.Username       = req.Username       ?? entity.Username;
            entity.Password       = req.Password       ?? entity.Password;
            entity.ResetLinkUrl      = req.ResetLinkUrl      ?? entity.ResetLinkUrl;
            entity.RotationUrl       = req.RotationUrl       ?? entity.RotationUrl;
            entity.ModemGatewayIp    = req.ModemGatewayIp    ?? entity.ModemGatewayIp;
            entity.LocalNicIp        = req.LocalNicIp        ?? entity.LocalNicIp;
            if (req.AutoRotateMinutes.HasValue)
                entity.AutoRotateMinutes = Math.Max(0, req.AutoRotateMinutes.Value);

            await db.SaveChangesAsync();
            return Results.Ok(entity);
        });

        prx.MapDelete("/{id}", async (
            string id,
            BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            BoxPhone.Runtime.Actors.DeviceActorSupervisor supervisor,
            CancellationToken ct) =>
        {
            var entity = await db.ProxyProfiles.FindAsync([id], ct);
            if (entity is null) return Results.NotFound();

            // Immediately engage HardKillSwitch on any device that was using this proxy so 0 bytes leak!
            var affectedDevices = await db.Devices
                .Where(d => d.AssignedProxyId == id || d.ProxyProfileId == id)
                .ToListAsync(ct);

            foreach (var dev in affectedDevices)
            {
                killSwitch.Engage(dev.Serial, KillReason.ProxyDisconnected);
                dev.AssignedProxyId   = null;
                dev.ProxyProfileId    = null;
                dev.LastKnownIp       = null;
                dev.LastKnownIsp      = null;
                dev.LastKnownTimezone = null;
                if (supervisor.TryGet(dev.Serial, out var act) && act is BoxPhone.Runtime.Actors.DeviceActor ca)
                    ca.UpdateNetworkTelemetry(string.Empty, 0);
            }

            db.ProxyProfiles.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // POST /api/proxies/{id}/assign/{serial} — Strict 1:1 exclusive proxy assignment to a single device
        prx.MapPost("/{id}/assign/{serial}", async (
            string id,
            string serial,
            BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            BoxPhone.Runtime.Actors.DeviceActorSupervisor supervisor,
            BoxPhone.Server.Services.PcUsbNetworkCoordinator coordinator,
            CancellationToken ct) =>
        {
            var proxy  = await db.ProxyProfiles.FindAsync([id], ct);
            var device = await db.Devices.FindAsync([serial], ct);
            if (proxy is null)  return Results.NotFound(new { error = "Proxy not found" });
            if (device is null) return Results.NotFound(new { error = "Device not found" });

            // Enforce strict 1:1 — if another phone previously held this proxy, detach & lock that phone immediately!
            var previousOwners = await db.Devices
                .Where(d => d.Serial != serial && (d.AssignedProxyId == id || d.ProxyProfileId == id))
                .ToListAsync(ct);

            foreach (var oldDev in previousOwners)
            {
                killSwitch.Engage(oldDev.Serial, KillReason.ManualOverride);
                oldDev.AssignedProxyId   = null;
                oldDev.ProxyProfileId    = null;
                oldDev.LastKnownIp       = null;
                oldDev.LastKnownIsp      = null;
                oldDev.LastKnownTimezone = null;
                if (supervisor.TryGet(oldDev.Serial, out var oldAct) && oldAct is BoxPhone.Runtime.Actors.DeviceActor caOld)
                    caOld.UpdateNetworkTelemetry(string.Empty, 0);
            }

            device.AssignedProxyId = id;
            device.ProxyProfileId  = id;
            device.NetworkMode     = "pc-proxy";
            await db.SaveChangesAsync(ct);

            var verifyRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(serial, "pc-proxy", false, ct);
            return Results.Ok(verifyRes);
        });

        // POST /api/proxies/smart-setup — Strict 1:1 bulk parser (NEVER shares 1 proxy across multiple phones!)
        prx.MapPost("/smart-setup", async (
            [FromBody] SmartProxySetupRequest req,
            BoxPhoneDbContext db,
            BoxPhone.Server.Services.PcUsbNetworkCoordinator coordinator,
            CancellationToken ct) =>
        {
            var lines = (req.RawList ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            string defaultType = string.Equals(req.Protocol, "http", StringComparison.OrdinalIgnoreCase)
                ? "ExternalHttp"
                : "ExternalSocks5";
            int autoMins = Math.Max(0, req.AutoRotateMinutes ?? 0);

            int imported = 0;
            var newlyCreatedIds = new List<string>();
            foreach (string rawLine in lines)
            {
                if (FlexibleProxyParserHelper.TryParse(rawLine, out var parsed))
                {
                    string? resetUrl = !string.IsNullOrWhiteSpace(parsed.RotationUrl)
                        ? parsed.RotationUrl
                        : (!string.IsNullOrWhiteSpace(req.DefaultResetUrl) ? req.DefaultResetUrl.Trim() : null);

                    string pType = parsed.ExplicitHttp ? "ExternalHttp" : defaultType;
                    var entity = new ProxyProfileEntity
                    {
                        Id                = Guid.NewGuid().ToString(),
                        Name              = $"{parsed.Host}:{parsed.Port}",
                        Type              = pType,
                        Host              = parsed.Host,
                        Port              = parsed.Port,
                        Username          = parsed.User,
                        Password          = parsed.Pass,
                        RotationUrl       = resetUrl,
                        ResetLinkUrl      = resetUrl,
                        AutoRotateMinutes = autoMins,
                        IsHealthy         = true,
                        CreatedUtc        = DateTimeOffset.UtcNow
                    };
                    db.ProxyProfiles.Add(entity);
                    newlyCreatedIds.Add(entity.Id);
                    imported++;
                }
            }
            await db.SaveChangesAsync(ct);

            // Strict 1-to-1 exclusive assignment: 1 proxy line → AT MOST 1 phone! NEVER reuse an assigned proxy!
            var allProxies = (await db.ProxyProfiles.ToListAsync(ct))
                .OrderByDescending(p => p.CreatedUtc)
                .ToList();
            var devices = await db.Devices.OrderBy(d => d.Serial).ToListAsync(ct);

            var targetSet = req.TargetSerials is { Count: > 0 }
                ? new HashSet<string>(req.TargetSerials, StringComparer.OrdinalIgnoreCase)
                : null;

            var candidateDevices = targetSet is not null
                ? devices.Where(d => targetSet.Contains(d.Serial)).ToList()
                : devices.Where(d => string.IsNullOrWhiteSpace(d.AssignedProxyId)).ToList();

            // Free proxies = proxies NOT held by any non-candidate device (plus newly imported proxies first)
            var candidateSerialSet = candidateDevices.Select(d => d.Serial).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var usedIds = new HashSet<string>(
                devices.Where(d => !candidateSerialSet.Contains(d.Serial) && !string.IsNullOrWhiteSpace(d.AssignedProxyId))
                       .Select(d => d.AssignedProxyId!),
                StringComparer.Ordinal);

            int assigned = 0;
            var assignedSerials = new List<string>();
            foreach (var dev in candidateDevices)
            {
                // Prefer newly imported unused proxies first, then any other free proxy in pool — NEVER shared!
                var free = allProxies.FirstOrDefault(p => newlyCreatedIds.Contains(p.Id) && !usedIds.Contains(p.Id))
                           ?? allProxies.FirstOrDefault(p => !usedIds.Contains(p.Id));
                if (free is null) break;

                dev.AssignedProxyId = free.Id;
                dev.ProxyProfileId  = free.Id;
                dev.NetworkMode     = "pc-proxy";
                usedIds.Add(free.Id);
                assigned++;
                assignedSerials.Add(dev.Serial);
            }
            await db.SaveChangesAsync(ct);

            foreach (string s in assignedSerials)
            {
                string copy = s;
                _ = Task.Run(async () =>
                {
                    try { await coordinator.ApplyAndVerifyDeviceNetworkAsync(copy, "pc-proxy", false, CancellationToken.None); }
                    catch { }
                });
            }

            int lockedWithoutProxy = devices.Count(d => string.IsNullOrWhiteSpace(d.AssignedProxyId));
            return Results.Ok(new { imported, assigned, lockedWithoutProxy, totalPool = allProxies.Count });
        });

        // POST /api/proxies/auto-detect-dcom — Scan PC network interfaces for USB 4G HiLink modems
        prx.MapPost("/auto-detect-dcom", async (BoxPhoneDbContext db, CancellationToken ct) =>
        {
            int detected = 0;
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    // Huawei HiLink / ZTE USB 4G RNDIS default subnet 192.168.8.x or description match
                    bool isUsbModem = ip.StartsWith("192.168.8.", StringComparison.Ordinal)
                        || nic.Description.Contains("RNDIS", StringComparison.OrdinalIgnoreCase)
                        || nic.Description.Contains("HUAWEI", StringComparison.OrdinalIgnoreCase)
                        || nic.Description.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase);

                    if (!isUsbModem) continue;

                    bool exists = await db.ProxyProfiles.AnyAsync(p => p.LocalNicIp == ip, ct);
                    if (!exists)
                    {
                        db.ProxyProfiles.Add(new ProxyProfileEntity
                        {
                            Id             = Guid.NewGuid().ToString(),
                            Name           = $"USB 4G ({ip})",
                            Type           = "DcomHiLink",
                            Host           = "192.168.8.1",
                            Port           = 80,
                            ModemGatewayIp = "192.168.8.1",
                            LocalNicIp     = ip,
                            CreatedUtc     = DateTimeOffset.UtcNow
                        });
                        detected++;
                    }
                }
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { detected });
        });

        // ---- Workflow CRUD -----------------------------------------------

        var wf = app.MapGroup("/api/workflows").RequireAuthorization();

        wf.MapGet("/", async (BoxPhoneDbContext db) =>
            Results.Ok(await db.Workflows.OrderBy(w => w.Name).ToListAsync()));

        wf.MapGet("/{id}", async (string id, BoxPhoneDbContext db) =>
        {
            var w = await db.Workflows.FindAsync(id);
            return w is null ? Results.NotFound() : Results.Ok(w);
        });

        wf.MapPost("/", async (
            [FromBody] UpsertWorkflowRequest req,
            BoxPhoneDbContext db) =>
        {
            // Upsert by name
            var existing = await db.Workflows.FirstOrDefaultAsync(w => w.Name == req.Name);
            if (existing is not null)
            {
                existing.TargetApp   = req.TargetApp;
                existing.JsonContent = req.JsonContent;
                existing.ModifiedUtc = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                return Results.Ok(existing);
            }

            var entity = new WorkflowDefinitionEntity
            {
                Id          = Guid.NewGuid().ToString(),
                Name        = req.Name,
                TargetApp   = req.TargetApp,
                JsonContent = req.JsonContent,
                CreatedUtc  = DateTimeOffset.UtcNow,
                ModifiedUtc = DateTimeOffset.UtcNow
            };
            db.Workflows.Add(entity);
            await db.SaveChangesAsync();
            return Results.Created($"/api/workflows/{entity.Id}", entity);
        });

        wf.MapDelete("/{id}", async (string id, BoxPhoneDbContext db) =>
        {
            var entity = await db.Workflows.FindAsync(id);
            if (entity is null) return Results.NotFound();
            db.Workflows.Remove(entity);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    private static bool IsAllowedProxyType(string? type)
        => string.Equals(type, "ExternalSocks5", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "ExternalHttp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "DcomHiLink", StringComparison.OrdinalIgnoreCase);
}

// DTO records
public sealed record CreateProxyRequest(
    string  Name,
    string  Type,
    string  Host,
    int     Port,
    string? Username       = null,
    string? Password       = null,
    string? ResetLinkUrl   = null,
    string? RotationUrl    = null,
    string? ModemGatewayIp = null,
    string? LocalNicIp     = null);

public sealed record UpdateProxyRequest(
    string? Name              = null,
    string? Host              = null,
    int?    Port              = null,
    string? Username          = null,
    string? Password          = null,
    string? ResetLinkUrl      = null,
    string? RotationUrl       = null,
    string? ModemGatewayIp    = null,
    string? LocalNicIp        = null,
    int?    AutoRotateMinutes = null);

public sealed record UpsertWorkflowRequest(
    string Name,
    string TargetApp,
    string JsonContent);

public sealed record SmartProxySetupRequest(
    string        RawList,
    string?       DefaultResetUrl   = null,
    int?          AutoRotateMinutes = 0,
    string?       Protocol          = "auto",
    List<string>? TargetSerials     = null);

internal static class FlexibleProxyParserHelper
{
    public static bool TryParse(
        string raw,
        out (string Host, int Port, string? User, string? Pass, string? RotationUrl, bool ExplicitHttp) result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('#')) return false;

        string[] mainAndRot = raw.Split('|', 2, StringSplitOptions.TrimEntries);
        string   line       = mainAndRot[0];
        string?  rotUrl     = mainAndRot.Length > 1 && !string.IsNullOrWhiteSpace(mainAndRot[1])
                                ? mainAndRot[1] : null;

        bool explicitHttp = line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                         || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        // Strip socks5:// or http:// scheme if pasted
        int schemeIdx = line.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0) line = line[(schemeIdx + 3)..];

        // Format A: user:pass@host:port
        int atIdx = line.LastIndexOf('@');
        if (atIdx > 0)
        {
            string authPart = line[..atIdx];
            string hostPart = line[(atIdx + 1)..];
            var hp = hostPart.Split(':');
            var up = authPart.Split(':', 2);
            if (hp.Length == 2 && int.TryParse(hp[1], out int p1))
            {
                result = (hp[0], p1, up[0], up.Length > 1 ? up[1] : null, rotUrl, explicitHttp);
                return true;
            }
        }

        // Format B: host:port or host:port:user:pass
        string[] parts = line.Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[1], out int port) && !string.IsNullOrWhiteSpace(parts[0]))
        {
            string? user = parts.Length >= 3 ? parts[2] : null;
            string? pass = parts.Length >= 4 ? string.Join(':', parts.Skip(3)) : null;
            result = (parts[0], port, user, pass, rotUrl, explicitHttp);
            return true;
        }

        return false;
    }
}

