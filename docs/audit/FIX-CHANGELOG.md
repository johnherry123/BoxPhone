# Remediation Changelog

All modifications below were applied directly to the working tree on top of baseline commit `16e48c7` (`main`).

---

## 1. Build Configuration, Dependencies & CI

| File | Summary of Change | Issue Addressed |
|---|---|---|
| [`Directory.Build.props`](../../Directory.Build.props) | Removed `<NoWarn>$(NoWarn);NU1902;NU1903</NoWarn>`; enabled `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditLevel>moderate</NuGetAuditLevel>`, `<NuGetAuditMode>all</NuGetAuditMode>`. | `BP-001` |
| [`src/BoxPhone.Infrastructure/BoxPhone.Infrastructure.csproj`](../../src/BoxPhone.Infrastructure/BoxPhone.Infrastructure.csproj) | Pinned patched packages `SQLitePCLRaw.lib.e_sqlite3 2.1.14`, `System.Security.Cryptography.Pkcs 10.0.15`, `System.Security.Cryptography.Xml 10.0.15`; removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>`. | `BP-001`, `BP-011` |
| [`src/BoxPhone.Shared/BoxPhone.Shared.csproj`](../../src/BoxPhone.Shared/BoxPhone.Shared.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`src/BoxPhone.Android/BoxPhone.Android.csproj`](../../src/BoxPhone.Android/BoxPhone.Android.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`src/BoxPhone.Networking/BoxPhone.Networking.csproj`](../../src/BoxPhone.Networking/BoxPhone.Networking.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`src/BoxPhone.Runtime/BoxPhone.Runtime.csproj`](../../src/BoxPhone.Runtime/BoxPhone.Runtime.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`src/BoxPhone.Application/BoxPhone.Application.csproj`](../../src/BoxPhone.Application/BoxPhone.Application.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`src/BoxPhone.Server/BoxPhone.Server.csproj`](../../src/BoxPhone.Server/BoxPhone.Server.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`src/BoxPhone.Vision/BoxPhone.Vision.csproj`](../../src/BoxPhone.Vision/BoxPhone.Vision.csproj) | Removed `<LangVersion>preview</LangVersion>`; retained `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` strictly for FFmpeg native pointers; added `<InternalsVisibleTo Include="BoxPhone.Tests" />`. | `BP-011`, `VIS-002` |
| [`tools/BoxPhone.DevHarness/BoxPhone.DevHarness.csproj`](../../tools/BoxPhone.DevHarness/BoxPhone.DevHarness.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`tools/BoxPhone.NetworkHarness/BoxPhone.NetworkHarness.csproj`](../../tools/BoxPhone.NetworkHarness/BoxPhone.NetworkHarness.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`tools/BoxPhone.RuntimeHarness/BoxPhone.RuntimeHarness.csproj`](../../tools/BoxPhone.RuntimeHarness/BoxPhone.RuntimeHarness.csproj) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. | `BP-011` |
| [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) *(new)* | Added automated CI workflow running restore, vulnerable-package check, `-warnaserror` Release build, full tests + Cobertura artifact upload. | `BP-006` |

---

## 2. Shared, Infrastructure & Vision Fixes

| File | Summary of Change | Issue Addressed |
|---|---|---|
| [`src/BoxPhone.Shared/Security/SecurityValidation.cs`](../../src/BoxPhone.Shared/Security/SecurityValidation.cs) | Replaced `[LibraryImport]` + `GetLastPInvokeError()` in `DpapiNative` with safe `[DllImport]` + `Marshal.GetLastWin32Error()` so `BoxPhone.Shared` builds cleanly without `/unsafe`. | `BP-011` |
| [`src/BoxPhone.Infrastructure/Persistence/DatabaseMaintenanceService.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseMaintenanceService.cs) *(new)* | Added `CheckIntegrityAsync` (`PRAGMA quick_check`), live WAL `CreateBackupAsync` (`VACUUM INTO $dest` + post-backup verify), validated `RestoreFromBackupAsync` (`SqliteConnection.ClearAllPools()`, WAL/SHM cleanup, pre/post `integrity_check`), and transactional `PruneExpiredDataAsync`. | `OPS-001` |
| [`src/BoxPhone.Infrastructure/PersistenceServiceExtensions.cs`](../../src/BoxPhone.Infrastructure/PersistenceServiceExtensions.cs) | Registered `DatabaseMaintenanceService` as Singleton. | `OPS-001` |
| [`src/BoxPhone.Vision/H264FrameDecoder.cs`](../../src/BoxPhone.Vision/H264FrameDecoder.cs) | Exposed public `IsStubMode` and static `IsFfmpegAvailable`; fixed `_cts` disposal race in `Start()` / `DisposeAsync()` by capturing local `CancellationToken` and disposing `_cts` only after awaiting `_decodeLoop`. | `BP-009`, `VIS-001` |
| [`src/BoxPhone.Vision/PaddleOcrOnnxEngine.cs`](../../src/BoxPhone.Vision/PaddleOcrOnnxEngine.cs) | Changed `DecodeCtcGreedy` to `internal`, implemented row-wise Softmax probability normalization and `MinTokenConfidence = 0.35f` filter instead of averaging uncalibrated raw logits. | `VIS-002`, `AUTH-004` |

---

## 3. Application, Server Endpoints, Hubs, Relay & Ops Scripts

| File | Summary of Change | Issue Addressed |
|---|---|---|
| [`src/BoxPhone.Application/Services/RemoteControlAuditTracker.cs`](../../src/BoxPhone.Application/Services/RemoteControlAuditTracker.cs) *(new)* | Added structured, zero-secret remote control diagnostics tracker recording `CorrelationId`, `ControlSessionId`, operation timestamps, duplicate/lease-block counters, connection errors, allowlisted reported codes (`F00`/`F01`/etc.), `BoxPhoneVersion`, `AndroidVersion`, and `RelatedAppVersion`. | Incident §11 |
| [`src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs) | Updated `TryRecordVisionDetectionAsync` to record critical provider codes (`F00`, `F01`, `F02`, `D01`, `M01`, `M02`, `CAPTCHA`, `ACCOUNT_RESTRICTED`) even when device session starts from `Idle`. | Incident §6, §7 |
| [`src/BoxPhone.Application/Services/PublicShareTunnelService.cs`](../../src/BoxPhone.Application/Services/PublicShareTunnelService.cs) | Tracked active controllable customer share viewers & recent activity per serial (`IsDeviceInActiveCustomerControl`). | Incident §6, §9 |
| [`src/BoxPhone.Application/Services/ProxyAutoRotationService.cs`](../../src/BoxPhone.Application/Services/ProxyAutoRotationService.cs) | Deferred proactive cron IP rotation (`AutoRotateMinutes`) while a customer actively controls the device via Share link. | Incident §6 |
| [`src/BoxPhone.Application/Orders/OrderCaptureCoordinator.cs`](../../src/BoxPhone.Application/Orders/OrderCaptureCoordinator.cs) | Deferred background `AutoResetAfterOrderCaptured` while `ShopeeAuthSessionManager` or Customer Share control session is active. | Incident §6 |
| [`src/BoxPhone.Application/Services/RealDeviceTransportFactory.cs`](../../src/BoxPhone.Application/Services/RealDeviceTransportFactory.cs) | Recorded Android OS & `com.shopee.vn` version metadata and disconnect events into `RemoteControlAuditTracker`. | Incident §11 |
| [`src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs) *(new)* | Added thread-safe per-device exclusive control lease manager with TTL expiry, takeover support, and `CanControl` checks. | `SEC-001`, `AUTH-003` |
| [`src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs`](../../src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs) | Added unique `deliveryId`, `sentAtUtc`, `X-BoxPhone-Delivery-Id`, and `X-BoxPhone-Timestamp` headers signed with HMAC-SHA256. | `SEC-004` |
| [`src/BoxPhone.Server/Program.cs`](../../src/BoxPhone.Server/Program.cs) | Configured Serilog rolling file caps (`50 MB`, `rollOnFileSizeLimit: true`, `retainedFileCountLimit: 30`) on bootstrap and host loggers. | `OPS-001` |
| [`src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs) | Enforced `RequireSignedTokens = true`, `RequireExpirationTime = true`, `ValidateLifetime = true`, plus optional `Jwt:ValidIssuer` and `Jwt:ValidAudience`. | `BP-003` |
| [`src/BoxPhone.Server/Hosting/CoreServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/CoreServiceExtensions.cs) | Registered `DeviceControlLeaseManager` and `RemoteControlAuditTracker` Singletons and wired `ShopeeAuthSessionManager` / `PublicShareTunnelService` into `OrderCaptureCoordinator`. | `SEC-001`, Incident §6/§11 |
| [`src/BoxPhone.Server/Api/AdminDatabaseEndpoints.cs`](../../src/BoxPhone.Server/Api/AdminDatabaseEndpoints.cs) *(new)* | Added authorized endpoints `GET /api/admin/database/integrity`, `POST /api/admin/database/backup`, and `POST /api/admin/database/prune`. | `OPS-001`, `BP-008` |
| [`src/BoxPhone.Server/Hosting/EndpointExtensions.cs`](../../src/BoxPhone.Server/Hosting/EndpointExtensions.cs) | Mapped `MapAdminDatabaseEndpoints()`, `/health/live`, `/health/ready` (checking DB integrity + Vision/FFmpeg availability), serial validation, and controller ID extraction on `/ws/stream/{serial}` and `/ws/video/{serial}`. | `OPS-001`, `BP-009`, `SEC-001` |
| [`src/BoxPhone.Server/Api/DeviceEndpoints.cs`](../../src/BoxPhone.Server/Api/DeviceEndpoints.cs) | Added `GET/POST/DELETE /api/devices/{serial}/control-lock`, `GET/DELETE /api/devices/{serial}/diagnostics`, `Cache-Control: no-store` on `/frame.png`, and enforced `DeviceControlLeaseManager` checks (`423 Locked`) on `workflow/start`, `paste`, `key`, and `open-url`. | `SEC-001`, `AUTH-003`, Incident §11 |
| [`src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs) | Validated explicit serials (`IsValidDeviceSerial`), enforced `ShopeeAuthSessionManager.IsAutomationBlocked` and `DeviceControlLeaseManager.CanControl` in `/run` (`409 Conflict` / `blockedByAuthOrLock`). | `AUTH-001`, `SEC-001`, `SEC-003` |
| [`src/BoxPhone.Server/Hubs/DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs) | Added serial validation, `DeviceControlLeaseManager` enforcement (`SendTouch`, `SendKey`, `StartWorkflow`), and `ShopeeAuthSessionManager` automation/IP-rotation locks (`StartWorkflow`, `TriggerIpRotation`). | `AUTH-002`, `SEC-001`, `SEC-003` |
| [`src/BoxPhone.Server/Services/VideoRelayService.cs`](../../src/BoxPhone.Server/Services/VideoRelayService.cs) | Enforced `DeviceControlLeaseManager.CanControl`, deduplicated repeat `TouchBegin`/`TouchEnd`, synthesized clean `TouchEnd` release on abrupt WS disconnect, and recorded control session diagnostics. | `SEC-001`, `AUTH-003`, Incident §5/§8 |
| [`src/BoxPhone.Server/Api/ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs) | Protected `SecretKey` at rest (DPAPI), enforced SSRF & serial filters, enforced leases (`423`), added `Cache-Control: no-store` on guest frames, stopped synthetic `KEYCODE_WAKEUP` on `refresh-video`, returned `503` when scrcpy restarts, serialized per-serial actions, and added allowlisted `/report-issue`. | `SEC-001`..`SEC-003`, Incident §5/§10 |
| [`src/BoxPhone.Server/wwwroot/watch.html`](../../src/BoxPhone.Server/wwwroot/watch.html) & [`control-center.js`](../../src/BoxPhone.Server/wwwroot/js/control-center.js) | Fixed HTTP-vs-WebSocket key ordering race (`pasteChains` / `PASTE_QUEUES`), scoped `pasteChains` per serial, supported Ctrl+V in `watch.html`, released open drags/wheel timers on `blur`/`offline`, avoided wake-on-focus during active OTP, and added `"⚠ Báo lỗi"` button. | Incident §5, §10 |
| [`src/BoxPhone.Server/Api/OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs) | Validated `DeviceSerial` with `IsValidDeviceSerial` in `POST /api/orders/accounts` and `POST /api/orders/capture`. | `SEC-003` |
| [`Start-BoxPhone.bat`](../../Start-BoxPhone.bat) | Extended graceful stop wait up to 12s before `taskkill /F`, added `MAX_RESTARTS=5` crash-loop guard, clean exit on code 0, and `--production` / `BOXPHONE_ENVIRONMENT` override. | `BP-002`, `BP-004`, `BP-005` |
| [`Start-BoxPhone-Production.bat`](../../Start-BoxPhone-Production.bat) *(new)* | Fail-closed Production launcher requiring `appsettings.Production.json` or `Jwt__Key` env var with zero silent crash restart loop. | `BP-002`, `BP-003`, `BP-004` |
| [`tools/README.md`](../../tools/README.md) | Reconciled binary tracking documentation with `.gitignore`, documented `tools/apks/`, and added checksum/trust guidance for external FFmpeg DLLs. | `BP-010`, `BP-009` |

---

## 4. Regression & Audit Tests Added / Stabilized

| File | Summary of Change | Issue Addressed |
|---|---|---|
| [`tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs) *(new)* | Added 10 tests covering build audit rules, lease concurrency, REST/Share/Workflow/DeviceHub guards, encrypted shares, SSRF rejection, DB backup/corrupt-restore/prune, Softmax OCR, H264 dispose race, T3 webhook replay headers, and health probes. | All `P0`/`P1` items |
| [`tests/BoxPhone.Tests/Audit/RemoteControlIncidentTests.cs`](../../tests/BoxPhone.Tests/Audit/RemoteControlIncidentTests.cs) *(new)* | Added 6 tests covering `503` vs `400` scrcpy unavailability, no-wake `refresh-video`, `no-store` frames, WS duplicate touch drop & abrupt-disconnect `TouchEnd` release, customer-active proxy/reset deferral, `F00` reporting, zero-secret logging, and frontend queue order. | Incident §12 |
| [`tests/BoxPhone.Tests/Transport/Batch4AndroidTests.cs`](../../tests/BoxPhone.Tests/Transport/Batch4AndroidTests.cs) | Replaced racy 15ms wall-clock timer cancellation with deterministic `CancelOnFlushStream` post-`KeyDown` flush cancellation. | `DEV-001` |
| [`tests/BoxPhone.Tests/Phase7/SessionStateMachineTests.cs`](../../tests/BoxPhone.Tests/Phase7/SessionStateMachineTests.cs) | Replaced blind `Task.Delay(600)` actor mailbox polling with `TaskCompletionSource` synchronization and synchronized `callLog` updates in `SessionRotationOrderTests`. | `DEV-002` |
| [`tests/BoxPhone.Tests/Runtime/ActorTests.cs`](../../tests/BoxPhone.Tests/Runtime/ActorTests.cs) | Replaced blind `Task.Delay(100)` / `Task.Delay(300)` mailbox polling in `DeviceActorTests` with `TaskCompletionSource` wait signals. | `DEV-003` |
