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
using BoxPhone.Infrastructure.Persistence;
using BoxPhone.Infrastructure.Persistence.Entities;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Api;

public static class ProxyEndpoints
{
    public static void MapProxyEndpoints(this IEndpointRouteBuilder app)
    {
        // ---- Proxy CRUD ------------------------------------------------

        var prx = app.MapGroup("/api/proxies").RequireAuthorization(BoxPhonePolicies.AdminOnly);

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
                    hasPassword        = !string.IsNullOrEmpty(p.Password),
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
            return p is null ? Results.NotFound() : Results.Ok(ToSafeProxyDto(p));
        });

        prx.MapPost("/", async (
            [FromBody] CreateProxyRequest req,
            BoxPhoneDbContext db,
            CancellationToken ct) =>
        {
            if (!IsAllowedProxyType(req.Type))
            {
                return Results.BadRequest(new
                {
                    error = "Loại Proxy không hợp lệ. Cấm dùng mạng trực tiếp PC (DirectPc) — chỉ chấp nhận ExternalSocks5, ExternalHttp hoặc DcomHiLink."
                });
            }
            if (req.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(req.Host))
                return Results.BadRequest(new { error = "Host hoặc Port proxy không hợp lệ (1..65535)." });

            if (!string.IsNullOrWhiteSpace(req.ResetLinkUrl) &&
                !SecurityValidation.ValidateOutboundHttpUrl(req.ResetLinkUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? resetErr))
            {
                return Results.BadRequest(new { error = $"ResetLinkUrl không hợp lệ: {resetErr}" });
            }

            if (!string.IsNullOrWhiteSpace(req.RotationUrl) &&
                !SecurityValidation.ValidateOutboundHttpUrl(req.RotationUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? rotErr))
            {
                return Results.BadRequest(new { error = $"RotationUrl không hợp lệ: {rotErr}" });
            }

            var entity = new ProxyProfileEntity
            {
                Id            = Guid.NewGuid().ToString(),
                Name          = req.Name,
                Type          = req.Type,
                Host          = req.Host.Trim(),
                Port          = req.Port,
                Username      = req.Username,
                Password      = ProxySecretProtector.Protect(req.Password),
                ResetLinkUrl  = req.ResetLinkUrl?.Trim(),
                RotationUrl   = req.RotationUrl?.Trim(),
                ModemGatewayIp= req.ModemGatewayIp,
                LocalNicIp    = req.LocalNicIp,
                CreatedUtc    = DateTimeOffset.UtcNow
            };
            db.ProxyProfiles.Add(entity);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/proxies/{entity.Id}", ToSafeProxyDto(entity));
        });

        prx.MapPut("/{id}", async (
            string id,
            [FromBody] UpdateProxyRequest req,
            BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            DeviceActorSupervisor supervisor,
            CancellationToken ct) =>
        {
            if (req.Port is int pVal && pVal is < 1 or > 65535)
                return Results.BadRequest(new { error = "Port proxy không hợp lệ (1..65535)." });

            if (!string.IsNullOrWhiteSpace(req.ResetLinkUrl) &&
                !SecurityValidation.ValidateOutboundHttpUrl(req.ResetLinkUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? resetErr))
            {
                return Results.BadRequest(new { error = $"ResetLinkUrl không hợp lệ: {resetErr}" });
            }

            if (!string.IsNullOrWhiteSpace(req.RotationUrl) &&
                !SecurityValidation.ValidateOutboundHttpUrl(req.RotationUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? rotErr))
            {
                return Results.BadRequest(new { error = $"RotationUrl không hợp lệ: {rotErr}" });
            }

            await PcUsbNetworkCoordinator.ProxyAssignmentLock.WaitAsync(ct);
            ProxyProfileEntity? entity;
            try
            {
                entity = await db.ProxyProfiles.FindAsync([id], ct);
                if (entity is null) return Results.NotFound();

                bool endpointOrCredChanged =
                    (req.Port is int nextPort && nextPort != entity.Port) ||
                    (req.Host is not null && !string.Equals(req.Host.Trim(), entity.Host, StringComparison.OrdinalIgnoreCase)) ||
                    (req.Username is not null && !string.Equals(req.Username, entity.Username, StringComparison.Ordinal)) ||
                    (req.Password is not null && req.Password != "••••••••");

                if (req.Port is int validPort)
                    entity.Port = validPort;

                entity.Name           = req.Name           ?? entity.Name;
                entity.Host           = req.Host?.Trim()   ?? entity.Host;
                entity.Username       = req.Username       ?? entity.Username;
                if (req.Password is not null && req.Password != "••••••••")
                    entity.Password = ProxySecretProtector.Protect(req.Password);
                entity.ResetLinkUrl   = req.ResetLinkUrl?.Trim() ?? entity.ResetLinkUrl;
                entity.RotationUrl    = req.RotationUrl?.Trim()  ?? entity.RotationUrl;
                entity.ModemGatewayIp = req.ModemGatewayIp ?? entity.ModemGatewayIp;
                entity.LocalNicIp     = req.LocalNicIp     ?? entity.LocalNicIp;
                if (req.AutoRotateMinutes.HasValue)
                    entity.AutoRotateMinutes = Math.Max(0, req.AutoRotateMinutes.Value);

                if (endpointOrCredChanged)
                {
                    var owners = await db.Devices
                        .Where(d => d.AssignedProxyId == id || d.ProxyProfileId == id)
                        .ToListAsync(ct);
                    foreach (var owner in owners)
                    {
                        killSwitch.Engage(owner.Serial, KillReason.ManualOverride);
                        owner.LastKnownIp       = null;
                        owner.LastKnownIsp      = null;
                        owner.LastKnownTimezone = null;
                        if (supervisor.TryGet(owner.Serial, out var act) && act is DeviceActor ca)
                            ca.UpdateNetworkTelemetry(string.Empty, 0);
                    }
                }

                await db.SaveChangesAsync(ct);
            }
            finally
            {
                PcUsbNetworkCoordinator.ProxyAssignmentLock.Release();
            }

            return Results.Ok(ToSafeProxyDto(entity));
        });

        prx.MapDelete("/{id}", async (
            HttpContext ctx,
            string id,
            BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            BoxPhone.Runtime.Actors.DeviceActorSupervisor supervisor,
            CancellationToken ct) =>
        {
            if (!DestructiveActionGuard.IsConfirmed(ctx))
                return DestructiveActionGuard.ConfirmationRequired($"Xóa cấu hình Proxy {id}");

            await PcUsbNetworkCoordinator.ProxyAssignmentLock.WaitAsync(ct);
            try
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
            }
            finally
            {
                PcUsbNetworkCoordinator.ProxyAssignmentLock.Release();
            }
        });

        // POST /api/proxies/{id}/assign/{serial} — Strict 1:1 exclusive proxy assignment to a single device
        prx.MapPost("/{id}/assign/{serial}", async (
            string id,
            string serial,
            BoxPhoneDbContext db,
            BoxPhone.Networking.KillSwitch.HardKillSwitch killSwitch,
            BoxPhone.Runtime.Actors.DeviceActorSupervisor supervisor,
            BoxPhone.Application.Services.PcUsbNetworkCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (!SecurityValidation.IsValidDeviceSerial(serial))
                return Results.BadRequest(new { error = "Serial thiết bị không hợp lệ." });

            await PcUsbNetworkCoordinator.ProxyAssignmentLock.WaitAsync(ct);
            try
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
            }
            finally
            {
                PcUsbNetworkCoordinator.ProxyAssignmentLock.Release();
            }

            // ApplyAndVerifyDeviceNetworkAsync acquires ProxyAssignmentLock internally, so invoke after releasing above.
            var verifyRes = await coordinator.ApplyAndVerifyDeviceNetworkAsync(serial, "pc-proxy", false, ct);
            return Results.Ok(verifyRes);
        });

        // POST /api/proxies/smart-setup — Strict 1:1 bulk parser (NEVER shares 1 proxy across multiple phones!)
        prx.MapPost("/smart-setup", async (
            [FromBody] SmartProxySetupRequest req,
            BoxPhoneDbContext db,
            BoxPhone.Application.Services.PcUsbNetworkCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(req.DefaultResetUrl) &&
                !SecurityValidation.ValidateOutboundHttpUrl(req.DefaultResetUrl, OutboundUrlPolicy.ProxyResetLink, out _, out string? defUrlErr))
            {
                return Results.BadRequest(new { error = $"DefaultResetUrl không hợp lệ: {defUrlErr}" });
            }

            var lines = (req.RawList ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            string defaultType = string.Equals(req.Protocol, "http", StringComparison.OrdinalIgnoreCase)
                ? "ExternalHttp"
                : "ExternalSocks5";
            int autoMins = Math.Max(0, req.AutoRotateMinutes ?? 0);

            int imported = 0;
            var newlyCreatedIds = new List<string>();
            var rejectedLines   = new List<string>();
            List<ProxyProfileEntity> allProxies;
            List<DeviceEntity> devices;
            int assigned = 0;
            var assignedSerials = new List<string>();

            await PcUsbNetworkCoordinator.ProxyAssignmentLock.WaitAsync(ct);
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);

                var existingKeys = (await db.ProxyProfiles.AsNoTracking()
                    .Select(p => new { p.Type, p.Host, p.Port, p.Username })
                    .ToListAsync(ct))
                    .Select(p => $"{p.Type}|{p.Host}|{p.Port}|{p.Username ?? string.Empty}".ToLowerInvariant())
                    .ToHashSet(StringComparer.Ordinal);

                long orderTick = 0;
                foreach (string rawLine in lines)
                {
                    if (!FlexibleProxyParserHelper.TryParse(rawLine, out var parsed))
                    {
                        if (!rawLine.TrimStart().StartsWith('#'))
                            rejectedLines.Add(rawLine);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.RotationUrl) &&
                        !SecurityValidation.ValidateOutboundHttpUrl(parsed.RotationUrl, OutboundUrlPolicy.ProxyResetLink, out _, out _))
                    {
                        rejectedLines.Add(rawLine);
                        continue;
                    }

                    string? resetUrl = !string.IsNullOrWhiteSpace(parsed.RotationUrl)
                        ? parsed.RotationUrl
                        : (!string.IsNullOrWhiteSpace(req.DefaultResetUrl) ? req.DefaultResetUrl.Trim() : null);

                    string pType = parsed.ExplicitHttp ? "ExternalHttp" : defaultType;
                    string dedupKey = $"{pType}|{parsed.Host}|{parsed.Port}|{parsed.User ?? string.Empty}".ToLowerInvariant();
                    if (!existingKeys.Add(dedupKey))
                        continue;

                    var entity = new ProxyProfileEntity
                    {
                        Id                = Guid.NewGuid().ToString(),
                        Name              = $"{parsed.Host}:{parsed.Port}",
                        Type              = pType,
                        Host              = parsed.Host,
                        Port              = parsed.Port,
                        Username          = parsed.User,
                        Password          = ProxySecretProtector.Protect(parsed.Pass),
                        RotationUrl       = resetUrl,
                        ResetLinkUrl      = resetUrl,
                        AutoRotateMinutes = autoMins,
                        IsHealthy         = true,
                        CreatedUtc        = DateTimeOffset.UtcNow.AddTicks(orderTick++)
                    };
                    db.ProxyProfiles.Add(entity);
                    newlyCreatedIds.Add(entity.Id);
                    imported++;
                }
                await db.SaveChangesAsync(ct);

                // Strict 1-to-1 exclusive assignment: 1 proxy line → AT MOST 1 phone! NEVER reuse an assigned proxy!
                allProxies = (await db.ProxyProfiles.ToListAsync(ct))
                    .OrderBy(p => p.CreatedUtc)
                    .ToList();
                var proxyById = allProxies.ToDictionary(p => p.Id, StringComparer.Ordinal);
                devices = await db.Devices.OrderBy(d => d.Serial).ToListAsync(ct);

                var targetSet = req.TargetSerials is { Count: > 0 }
                    ? new HashSet<string>(req.TargetSerials, StringComparer.OrdinalIgnoreCase)
                    : null;

                var candidateDevices = targetSet is not null
                    ? devices.Where(d => targetSet.Contains(d.Serial)).ToList()
                    : devices.Where(d => string.IsNullOrWhiteSpace(d.AssignedProxyId)).ToList();

                // Free proxies = proxies NOT held by any non-candidate device (preferring newly imported proxies in exact order)
                var candidateSerialSet = candidateDevices.Select(d => d.Serial).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var usedIds = new HashSet<string>(
                    devices.Where(d => !candidateSerialSet.Contains(d.Serial) && !string.IsNullOrWhiteSpace(d.AssignedProxyId))
                           .Select(d => d.AssignedProxyId!),
                    StringComparer.Ordinal);

                var orderedPool = newlyCreatedIds
                    .Select(id => proxyById.TryGetValue(id, out var p) ? p : null)
                    .Where(p => p is not null)
                    .Cast<ProxyProfileEntity>()
                    .Concat(allProxies.Where(p => !newlyCreatedIds.Contains(p.Id)))
                    .ToList();

                foreach (var dev in candidateDevices)
                {
                    var free = orderedPool.FirstOrDefault(p => !usedIds.Contains(p.Id));
                    if (free is null) break;

                    dev.AssignedProxyId = free.Id;
                    dev.ProxyProfileId  = free.Id;
                    dev.NetworkMode     = "pc-proxy";
                    usedIds.Add(free.Id);
                    assigned++;
                    assignedSerials.Add(dev.Serial);
                }
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            finally
            {
                PcUsbNetworkCoordinator.ProxyAssignmentLock.Release();
            }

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
            return Results.Ok(new
            {
                imported,
                assigned,
                lockedWithoutProxy,
                totalPool     = allProxies.Count,
                rejectedCount = rejectedLines.Count,
                rejectedLines = rejectedLines.Take(20).ToArray()
            });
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

        var wf = app.MapGroup("/api/workflows").RequireAuthorization(BoxPhonePolicies.OperatorOrAdmin);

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
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);

        wf.MapDelete("/{id}", async (HttpContext ctx, string id, BoxPhoneDbContext db) =>
        {
            if (!DestructiveActionGuard.IsConfirmed(ctx))
                return DestructiveActionGuard.ConfirmationRequired($"Xóa kịch bản Workflow {id}");

            var entity = await db.Workflows.FindAsync(id);
            if (entity is null) return Results.NotFound();
            db.Workflows.Remove(entity);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization(BoxPhonePolicies.AdminOnly);
    }

    private static object ToSafeProxyDto(ProxyProfileEntity p) => new
    {
        p.Id,
        p.Name,
        p.Type,
        p.Host,
        p.Port,
        p.Username,
        hasPassword = !string.IsNullOrEmpty(p.Password),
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
        p.CreatedUtc
    };

    private static bool IsAllowedProxyType(string? type)
        => string.Equals(type, "ExternalSocks5", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "ExternalHttp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "DcomHiLink", StringComparison.OrdinalIgnoreCase);
}
