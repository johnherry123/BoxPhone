# Security Findings & Remediation Report

This document details all P0, P1, and P2 security findings verified against commit `16e48c7` and the current repository state. **No actual secret values, tokens, passwords, or private keys are recorded.**

---

## Summary Table

| ID | Severity | Area | Target File(s) | Status |
|---|---|---|---|---|
| `BP-001` | **P0** | Supply Chain / NuGet Vulnerabilities | `Directory.Build.props`, `BoxPhone.Infrastructure.csproj` | **Verified Fixed** |
| `BP-003` | **P0** | JWT & Production Secret Hardening | `AuthServiceExtensions.cs`, `appsettings*.json` | **Verified Fixed** |
| `SEC-001` | **P0** | Concurrent Multi-Operator / Guest Share Control Collision | `DeviceControlLeaseManager.cs`, `DeviceEndpoints.cs`, `ShareEndpoints.cs`, `DeviceHub.cs`, `VideoRelayService.cs`, `WorkflowToolEndpoints.cs` | **Verified Fixed** |
| `SEC-002` | **P0** | Plaintext Customer Share Secrets in SQLite | `ShareEndpoints.cs` | **Verified Fixed** |
| `SEC-003` | **P0** | SSRF / Unsafe Scheme in Share Viewer Config & Missing Serial Validation | `ShareEndpoints.cs`, `WorkflowToolEndpoints.cs`, `OrderEndpoints.cs`, `DeviceHub.cs`, `EndpointExtensions.cs` | **Verified Fixed** |
| `AUTH-001` | **P0** | Automation & IP Rotation Bypass During Active OTP / F00 Block | `WorkflowToolEndpoints.cs`, `DeviceHub.cs` | **Verified Fixed** |
| `BP-011` | **P1** | Excess `AllowUnsafeBlocks` & `LangVersion=preview` Attack Surface | `src/*/*.csproj`, `tools/*/*.csproj`, `SecurityValidation.cs` | **Verified Fixed** |
| `SEC-004` | **P1** | Webhook Replay Protection Missing Delivery Id & Timestamp | `OrderExportAndT3Service.cs` | **Verified Fixed** |
| `OPS-001` | **P1** | Unbounded Serilog File Growth & Lack of Live Backup/Restore | `Program.cs`, `DatabaseMaintenanceService.cs`, `AdminDatabaseEndpoints.cs` | **Verified Fixed** |
| `SEC-005` | **INFO** | Git History Secret Audit | Git history (`main`, last 30 commits + pattern scan) | **Verified Clean** *(previously rotated legacy hashes remain revoked in `SecretGuard.cs`)* |

---

## Detailed Findings

### `BP-001` — Global Suppression of Vulnerable NuGet Advisories (`P0`)
- **File & Lines**: [`Directory.Build.props`](../../Directory.Build.props) (lines 1–7); [`src/BoxPhone.Infrastructure/BoxPhone.Infrastructure.csproj`](../../src/BoxPhone.Infrastructure/BoxPhone.Infrastructure.csproj)
- **Evidence**: Commit `16e48c7` contained `<NoWarn>$(NoWarn);NU1902;NU1903</NoWarn>` in `Directory.Build.props`. Removing the suppression revealed 3 vulnerable transitive NuGet packages in `BoxPhone.Infrastructure`:
  - `SQLitePCLRaw.lib.e_sqlite3 2.1.11`
  - `System.Security.Cryptography.Pkcs 9.0.0`
  - `System.Security.Cryptography.Xml 9.0.0`
- **Root Cause**: Transitive package resolution through `Microsoft.EntityFrameworkCore.Sqlite 10.0.0` and `Microsoft.EntityFrameworkCore.Design 10.0.0` selected unpatched transitive dependency versions while global warnings suppressed MSBuild vulnerability errors.
- **Impact Scope**: Potentially vulnerable native SQLite binaries and .NET XML/PKCS cryptography libraries loaded in server & DB layers.
- **Fix**:
  1. Replaced `NoWarn` in [`Directory.Build.props`](../../Directory.Build.props#L3-L5) with `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditLevel>moderate</NuGetAuditLevel>`, `<NuGetAuditMode>all</NuGetAuditMode>`.
  2. Pinned patched versions in `BoxPhone.Infrastructure.csproj` (`SQLitePCLRaw.lib.e_sqlite3 2.1.14`, `System.Security.Cryptography.Pkcs 10.0.15`, `System.Security.Cryptography.Xml 10.0.15`) without causing `NU1605` downgrade conflicts across the solution.
- **Verification**: `dotnet list BoxPhone.slnx package --vulnerable --include-transitive` reports zero vulnerable packages across all 12 projects; [`BuildConfig_EnablesNuGetAudit_AndScopesUnsafeToVisionOnly`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L65-L96) asserts `Directory.Build.props` contains `<NuGetAudit>true</NuGetAudit>` and excludes `NU1902`/`NU1903`.
- **Status**: **Verified Fixed**.

### `BP-003` — Weak JWT Validation Settings & Placeholder Secret Handling (`P0`)
- **File & Lines**: [`src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs#L14-L38); [`src/BoxPhone.Server/Auth/SecretGuard.cs`](../../src/BoxPhone.Server/Auth/SecretGuard.cs)
- **Evidence**: On `16e48c7`, `TokenValidationParameters` in `AuthServiceExtensions.cs` did not explicitly enforce `RequireSignedTokens`, `RequireExpirationTime`, `ValidateLifetime`, or configurable issuer/audience validation. Meanwhile `appsettings.json` carries placeholder defaults (`Jwt:Key`, `Auth:ApiKey`, `T3Integration:WebhookSecret`), guarded at runtime in non-Development/non-test environments by `SecretGuard.EnsureSafe`.
- **Root Cause**: Implicit defaults on `TokenValidationParameters` and lack of configurable `ValidIssuer`/`ValidAudience` support.
- **Impact Scope**: Weak/non-expiring tokens could be accepted if issued carelessly; placeholder configs require strict fail-closed startup in Production.
- **Fix**: Explicitly set `RequireSignedTokens = true`, `RequireExpirationTime = true`, `ValidateLifetime = true`, and opt-in `ValidIssuer` / `ValidAudience` from `Jwt:ValidIssuer` and `Jwt:ValidAudience` in [`AuthServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs#L25-L37). Added [`Start-BoxPhone-Production.bat`](../../Start-BoxPhone-Production.bat) failing closed before launch if `Production` secrets are not provided via `appsettings.Production.json` or environment variables.
- **Verification**: Release compile + `SecretGuardTests` + `HardeningTests` + `DeviceEndpointsTests` passing. Note: `Issuer`/`Audience` remain opt-in to keep compatibility with admin tooling JWTs without `iss`/`aud` claims unless configured.
- **Status**: **Verified Fixed**.

### `SEC-001` — Lack of Per-Device Exclusive Control Locks Across REST, Share, SignalR & WebSocket (`P0`)
- **File & Lines**: [`src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs), [`DeviceEndpoints.cs`](../../src/BoxPhone.Server/Api/DeviceEndpoints.cs#L244-L280), [`ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L397-L408), [`DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs#L43-L103), [`VideoRelayService.cs`](../../src/BoxPhone.Server/Services/VideoRelayService.cs#L276-L341)
- **Evidence**: Previously, multiple operators and writable Customer Share links (`allowControl = true`) could concurrently inject touches, keys, paste text, and URL launches into the same phone without coordination.
- **Root Cause**: No lease or ownership concept existed for active device control.
- **Impact Scope**: Concurrent users could hijack another operator's OTP entry, misroute touches/text, or collide with automated workflows.
- **Fix**: Implemented [`DeviceControlLeaseManager`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs) with sliding TTL locks, explicit takeover/release semantics, HTTP `423 Locked` enforcement on REST control endpoints (`paste`, `key`, `open-url`, `workflow/start`, `workflow-tools/run`, `/api/customer/{id}/action/{serial}`), `HubException` / drop enforcement in `DeviceHub`, and WebSocket control frame filtering in `VideoRelayService` (`/ws/stream/{serial}`, `/ws/customer/{id}/{serial}`).
- **Verification**: [`DeviceControlLeaseManager_EnforcesExclusiveLock_Takeover_AndTtlExpiry`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L102-L139) and [`ControlLock_Api_BlocksConcurrentOperatorAndCustomerShare_UntilReleased`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L142-L202).
- **Status**: **Verified Fixed**.

### `SEC-002` — Plaintext Storage of Customer Share `SecretKey` in SQLite (`P0`)
- **File & Lines**: [`src/BoxPhone.Server/Api/ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L99-L106) and [`ToDto`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L510-L530)
- **Evidence**: `POST /api/shares` saved `SecretKey = secret` in cleartext alongside `SecretKeyHash`. Any offline read or backup exposure of `boxphone.db` exposed active guest viewing/control secrets directly.
- **Root Cause**: UI admin DTO needed the reversible secret to render share URLs (`buildCustomerShareUrl`), so raw plaintext was persisted directly in SQLite.
- **Impact Scope**: SQLite at-rest exposure leaks guest control URLs for active shared phones.
- **Fix**: Encrypted `SecretKey` at rest using `ProxySecretProtector.Protect(secret)` (`dpapi:v1:` on Windows) when creating shares, decrypted via `ProxySecretProtector.Unprotect(...)` only inside admin-authenticated `ToDto(...)` responses, and updated `ValidateCustomerAccessAsync` fallback to unwrap `ProxySecretProtector.Unprotect`.
- **Verification**: [`ShareEndpoints_EncryptSecretAtRest_EnforceViewerSsrfGuard_AndValidateSerials`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L276-L327) asserts SQLite stores `dpapi:v1:` ciphertext while guest authentication and admin retrieval continue working. *(Limitation on non-Windows hosts noted in `REMAINING-RISKS.md`.)*
- **Status**: **Verified Fixed** (Windows DPAPI).

### `SEC-003` — Incomplete SSRF Validation on `/api/shares/viewer-config` & Missing Serial Validation (`P0`)
- **File & Lines**: [`ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L186-L208), [`WorkflowToolEndpoints.cs`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs#L92-L162), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs#L211-L280), [`DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs), [`EndpointExtensions.cs`](../../src/BoxPhone.Server/Hosting/EndpointExtensions.cs#L24-L45)
- **Evidence**:
  - `POST /api/shares/viewer-config` only checked `Uri.TryCreate` + `http/https`, permitting userinfo (`http://user:pass@host`) and cloud metadata hosts (`http://169.254.169.254/...`, `metadata.google.internal`).
  - `WorkflowToolEndpoints` (`/run`, `/stop-all`), `ShareEndpoints` (`/ws/customer`, `/frame`, `/action`), `OrderEndpoints` (`/accounts`, `/capture`), `DeviceHub`, and `/ws/stream/{serial}` accepted unvalidated serial strings.
- **Root Cause**: Endpoint-level validators had been applied to `DeviceEndpoints` and `ProxyEndpoints` previously, leaving sibling endpoints uncovered.
- **Fix**: Applied `SecurityValidation.ValidateOutboundHttpUrl(..., OutboundUrlPolicy.DeviceBrowserUrl, ...)` to `/viewer-config` and `SecurityValidation.IsValidDeviceSerial(...)` consistently across all serial-bearing REST, SignalR, and WebSocket entrypoints.
- **Verification**: Verified in `FullAuditRemediationTests` (`javascript:`, `169.254.169.254`, `../bad serial`, `bad;serial`, `bad;id` all rejected cleanly).
- **Status**: **Verified Fixed**.

### `AUTH-001` — Workflow & SignalR Bypass of Shopee OTP / F00 Automation Locks (`P0`)
- **File & Lines**: [`WorkflowToolEndpoints.cs`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs#L71-L152); [`DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs#L74-L108)
- **Evidence**: `DeviceEndpoints` checked `authSessions.IsAutomationBlocked(serial)`, whereas `POST /api/workflow-tools/run` and `DeviceHub.StartWorkflow` / `DeviceHub.TriggerIpRotation` could start workflows or trigger IP rotation even while `ShopeeAuthSessionManager` had locked the device for active OTP entry or `F00`/`F01`/CAPTCHA.
- **Fix**: Enforced `authSessions.IsAutomationBlocked(serial)` and `IsAuthSessionActive(serial)` inside `POST /api/workflow-tools/run` (returning HTTP `409 Conflict` / reporting `blockedByAuthOrLock`) and `DeviceHub` (`HubException`).
- **Verification**: [`WorkflowToolRun_And_DeviceHub_BlockExecution_WhenAuthSessionBlockedOrSerialInvalid`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L207-L270).
- **Status**: **Verified Fixed**.

### `BP-011` — Excess `AllowUnsafeBlocks` and `LangVersion=preview` Across Projects (`P1`)
- **File & Lines**: All 8 `src/*/*.csproj` and 3 `tools/*/*.csproj` files; [`src/BoxPhone.Shared/Security/SecurityValidation.cs`](../../src/BoxPhone.Shared/Security/SecurityValidation.cs)
- **Evidence**: `<LangVersion>preview</LangVersion>` was set in all 11 projects, and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` in 10 projects even though only `BoxPhone.Vision` requires `unsafe` pointer marshaling for FFmpeg frames.
- **Fix**: Converted `SecurityValidation.DpapiNative` from `[LibraryImport]` (source-generated unsafe stubs) to `[DllImport]` with `Marshal.GetLastWin32Error()`, removed `LangVersion=preview` everywhere, and restricted `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` solely to `BoxPhone.Vision.csproj`.
- **Verification**: Clean Release build with `-warnaserror` + `BuildConfig_EnablesNuGetAudit_AndScopesUnsafeToVisionOnly`.
- **Status**: **Verified Fixed**.

### `SEC-004` & `OPS-001` — Webhook Replay Headers, Log Size Bounds & DB Maintenance (`P1`)
- **File & Lines**: [`OrderExportAndT3Service.cs`](../../src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs#L316-L405), [`Program.cs`](../../src/BoxPhone.Server/Program.cs#L8-L35), [`DatabaseMaintenanceService.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseMaintenanceService.cs), [`AdminDatabaseEndpoints.cs`](../../src/BoxPhone.Server/Api/AdminDatabaseEndpoints.cs)
- **Evidence**: Outbound T3 webhooks lacked unique per-delivery ID/timestamp headers to support receiver replay windows; Serilog lacked file size/retention bounds; SQLite lacked safe online backup (`VACUUM INTO`) or expired row pruning.
- **Fix**: Added `deliveryId`, `sentAtUtc`, `X-BoxPhone-Delivery-Id`, `X-BoxPhone-Timestamp` (signed by `X-BoxPhone-Signature-256` HMAC-SHA256); bounded Serilog rolling logs (`50 MB`, `30` files); created `DatabaseMaintenanceService` + authenticated `/api/admin/database/{integrity,backup,prune}` endpoints.
- **Verification**: [`OrderExportWebhook_IncludesDeliveryId_Timestamp_AndValidHmacSignature`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L510-L567) and [`DatabaseMaintenance_CreatesVerifiedBackup_RejectsCorruptBackup_Restores_AndPrunes`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs#L333-L450).
- **Status**: **Verified Fixed**.

### `SEC-005` — Privacy & Log/DB Sensitive Data Inspection (`P0` Checklist Check)
- **Clipboard / Screen / OCR**: `ScreenTextRedactor` / masked account hints in `ShopeeAuthSessionManager` avoid persisting raw OTPs, cookies, or passwords in DB or Serilog logs. Screenshot/H.264 video frames remain transient in RAM (`DecoderRegistry`) unless `OrderCaptureCoordinator` stores order proofs outside `wwwroot` (`data/order-proofs`).
- **XSS / CSRF / CORS / IDOR**:
  - CSP (`no-referrer`), local static JS/assets (zero CDN scripts), and strict `HttpOnly` cookie non-use (API uses `X-Api-Key` / `Authorization: Bearer`) prevent classic ambient cookie CSRF.
  - Share portal isolates each customer link strictly to `AllowedSerialsCsv` verified in HMAC-SHA256 `FixedEquals(SecretKeyHash, ...)`, returning `403` on IDOR serial probes (`RefreshVideo_IdorForUnauthorizedSerial_Returns403`).
- **Git Secret Scan**: History check across `main` showed zero active cloud/bot secrets; previously revoked hashes remain blocked by `SecretGuard`.
