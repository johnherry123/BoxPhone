# BoxPhone — Round 2 Independent Audit & Remediation Report

**Repository:** `BoxPhone` (`main`, reviewed snapshot `4c54049f2790bf338d146ca53a579e7b99ff1eab`; prior baseline `16e48c7`)  
**Audit Date:** `2026-12-03`  
**Verified Build & Test Artifacts (Executed Post-Final Edit):**
- Baseline TRX (`4c54049`): [`TestResults/round2-baseline/baseline.trx`](../../TestResults/round2-baseline/baseline.trx)
- Baseline Coverage (`4c54049`): [`TestResults/round2-baseline/5e8308d3-1903-44c9-a787-9977da0614f3/coverage.cobertura.xml`](../../TestResults/round2-baseline/5e8308d3-1903-44c9-a787-9977da0614f3/coverage.cobertura.xml)
- Final TRX (Post-Remediation): [`TestResults/round2-final/final.trx`](../../TestResults/round2-final/final.trx)
- Final Coverage (Post-Remediation): [`TestResults/round2-final/607dc640-b3b3-40c8-b413-14b26a2e6a20/coverage.cobertura.xml`](../../TestResults/round2-final/607dc640-b3b3-40c8-b413-14b26a2e6a20/coverage.cobertura.xml)

---

## 1. Executive Verdict

Round 2 independently re-audited snapshot `4c54049` directly against source code, live SQLite databases, filesystem ACLs, host native binaries, and clean Release builds/tests rather than trusting Round 1 Markdown reports. All targeted P0/P1 findings (`BP-012` through `BP-022`), plus an undocumented baseline ambient-proxy regression (`478/479` -> `490/490`), have been fixed in source code and verified with automated regression and 8-device acceptance tests (`490/490` passed, `20/20` architecture tests passed, Cobertura coverage `62.91%` line / `47.97%` branch).

> [!IMPORTANT]
> **Production Deployment Status: NOT PRODUCTION READY (External & Hardware Gates Remain).**  
> All software-level P0/P1 remediations are verified under Release builds and automated mock/simulated QA transports. Production rollout remains gated on: (1) live USB acceptance testing with 5–10 physical Android phones, (2) provisioning missing external runtime binaries/models (`tools/scrcpy-server.jar`, FFmpeg `7.1.x` DLLs, ONNX weights), (3) non-placeholder production secrets, and (4) completing online NuGet vulnerability scanning (`dotnet list package --vulnerable --include-transitive`) without an upstream SSL `PartialChain` error.

---

## 2. Independent Baseline Verification & False-Positive / Prior-Fix Checks

### 2.1 Reality vs Round 1 Claims on `4c54049`

1. **Contradicted Baseline Claim — 1 Failing Test on `4c54049` (`478/479` Passed, `1` Failed):**
   - Round 1 docs reported `479/479` passing tests, but clean baseline execution on `4c54049` failed `SecurityHardeningRegressionTests.ExternalProxies_RedactResetUrlLogs_AndStopRetryingOn401Or429` (`OperationCanceledException` after `10s` in `ExternalSocks5Proxy.ConnectUpstreamAsync`).
   - **Root Cause:** `SharedRotationHandler` in both [`ExternalSocks5Proxy.cs`](../../src/BoxPhone.Networking/Upstream/ExternalSocks5Proxy.cs) and [`ExternalHttpProxy.cs`](../../src/BoxPhone.Networking/Upstream/ExternalHttpProxy.cs) omitted `UseProxy = false`, allowing host `http_proxy`/`https_proxy` environment variables to intercept upstream rotation and probe requests.
2. **Confirmed Prior Remediations Still Holding vs False Positives:**
   - **Verified intact (`BP-001`, `BP-003`, `BP-011`, `SEC-001`, `SEC-003`, `SEC-004`):** `Directory.Build.props` (`<NuGetAudit>true</NuGetAudit>`), leaf package pins verified offline in `src/BoxPhone.Infrastructure/obj/project.assets.json` (`SQLitePCLRaw.lib.e_sqlite3/2.1.14`, `System.Security.Cryptography.Pkcs/10.0.15`, `System.Security.Cryptography.Xml/10.0.15`), exclusive device control leases (`DeviceControlLeaseManager`), and `REM-001`..`REM-006` OTP locks all held cleanly.
   - **Verified Defect Behind Readiness (`BP-018`/`BP-021`):** While `H264FrameDecoder.IsStubMode` worked correctly, `YoloOnnxVisionEngine.IsStubMode` and `PaddleOcrOnnxEngine.IsStubMode` returned `false` whenever `_session == null` prior to initialization, hiding missing ONNX weights from readiness reporting.
   - **Additional Round 2 Gaps Caught During Independent Pass:** `POST /api/devices/batch-reset-session` previously used bare `.RequireAuthorization()` instead of `BoxPhonePolicies.OperatorOrAdmin`, `POST /api/shares` & `POST /api/orders/t3-token` returned initial secrets without `Cache-Control: no-store`, and `DELETE /api/orders/t3-tokens/{id}` & `DELETE /api/workflows/{id}` lacked `DestructiveActionGuard` confirmation checks. All were fixed directly.
3. **Database Snapshot Inspection (`src/BoxPhone.Server/boxphone-dev.db` & `boxphone.db`):**
   - Pre-Round 2 `boxphone-dev.db` held `1` legacy plaintext `ShareLinks.SecretKey` row (empty `SecretKeyHash`), `1` legacy plaintext `ProxyProfiles.Password` row, `RotateSsaidAndGaid = 1` on `tpl-shopee-vn-default`, and inherited `BUILTIN\Users` NTFS access.
4. **Host Dependency Probe (`2026-12-03`):**
   - `adb` present on `PATH`, `0` physical Android devices attached (`List of devices attached` empty).
   - `tools/scrcpy-server.jar` (`False`), `tools/ffmpeg/avcodec-61.dll` (`False`), `models/yolov8n_ui.onnx` (`False`), `models/paddleocr_rec.onnx` (`False`).
   - `tools/sockstun.apk` (`True`) and `tools/gnirehtet/gnirehtet-rust-win64/gnirehtet.exe` (`True`).

### 2.2 Baseline vs Final Test, Build, Vulnerability & Coverage Comparison

| Check / Metric | Round 2 Baseline (`4c54049`) | Round 2 Final (Post-Remediation) |
|---|---|---|
| `dotnet restore BoxPhone.slnx` | Exit `0` (`12` `NU1900` feed SSL warnings) | Exit `0` (`12` `NU1900` feed SSL warnings) |
| `dotnet list BoxPhone.slnx package --vulnerable --include-transitive` | Exit `1` (`PartialChain` SSL error reaching `api.nuget.org`) | Exit `1` (`PartialChain` SSL error reaching `api.nuget.org`; local pinned leaves verified) |
| `dotnet build BoxPhone.slnx -c Release --no-restore` | `0 Error(s)`, `0` C# compiler warnings (`12` `NU1900`, `15.08s`) | `0 Error(s)`, `0` C# compiler warnings (`12` `NU1900`, `13.09s`) |
| Full Suite (`dotnet test tests/BoxPhone.Tests/BoxPhone.Tests.csproj -c Release`) | `479` total: `478` passed, `1` failed, `0` skipped (`23 s`) | **`490` total: `490` passed, `0` failed, `0` skipped (`26 s`)** |
| Architecture Boundary Suite (`ArchitectureTests`) | Included above | **`20 / 20` Passed** |
| Cobertura Overall Coverage (`src/`) | `58.89%` line (`9981/16946`), `45.25%` branch (`3886/8586`) | **`62.91%` line (`11568/18386`), `47.97%` branch (`4502/9384`)** |

#### Final Per-Assembly Cobertura Coverage

| Assembly | Baseline Line | Baseline Branch | Final Line | Final Branch |
|---|---:|---:|---:|---:|
| `BoxPhone.Android` | 40.13% | 30.65% | **40.13%** | **30.65%** |
| `BoxPhone.Application` | 60.42% | 48.71% | **62.76%** | **50.68%** |
| `BoxPhone.Infrastructure` | 95.69% | 78.37% | **96.50%** | **77.46%** |
| `BoxPhone.Networking` | 42.77% | 33.98% | **42.18%** | **32.45%** |
| `BoxPhone.Runtime` | 78.51% | 69.82% | **82.93%** | **72.92%** |
| `BoxPhone.Server` | 65.52% | 35.54% | **74.09%** | **44.92%** |
| `BoxPhone.Shared` | 74.47% | 62.36% | **75.10%** | **62.63%** |
| `BoxPhone.Vision` | 36.90% | 39.83% | **39.09%** | **39.74%** |

---

## 3. Verified Findings, Root Causes & Remediations (`BP-012` – `BP-022`)

### Baseline Ambient Proxy Fix (`ExternalSocks5Proxy.cs`, `ExternalHttpProxy.cs`)
- **Root Cause:** `SharedRotationHandler` did not disable system proxy lookup (`UseProxy = false`), allowing `http_proxy` environment variables to intercept test and upstream rotation HTTP traffic.
- **Fix Applied:** Set `UseProxy = false` in [`ExternalSocks5Proxy.cs`](../../src/BoxPhone.Networking/Upstream/ExternalSocks5Proxy.cs) and [`ExternalHttpProxy.cs`](../../src/BoxPhone.Networking/Upstream/ExternalHttpProxy.cs).

### `BP-012`: Legacy Plaintext Secrets, Fail-Closed Storage, File ACLs, Archive Exclusions & Share Minimization
- **Root Cause:** Early schema rows stored raw `ShareLinks.SecretKey` and `ProxyProfiles.Password`; `ProxySecretProtector` degraded softly if DPAPI failed; `GET/PUT /api/shares` always returned plaintext secrets; database files lacked strict ACL stripping and `git archive` lacked `export-ignore` exclusions.
- **Fixes Applied:**
  - [`SecurityValidation.cs`](../../src/BoxPhone.Shared/Security/SecurityValidation.cs): Added `IsSecureStorageAvailable`, `RequiresProtection`, `ComputeSha256Hex`, and deterministic test hook; made `ProxySecretProtector.Protect`/`Unprotect` **fail closed** (`InvalidOperationException`) if secure storage is unavailable.
  - [`LegacySecretMigrator.cs`](../../src/BoxPhone.Infrastructure/Persistence/LegacySecretMigrator.cs) & [`DatabaseInitializer.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseInitializer.cs): Transactionally migrates legacy plaintext `ShareLinks.SecretKey` (backfilling `SecretKeyHash`) and `ProxyProfiles.Password` into DPAPI at startup without logging credentials.
  - [`SecureFilePermissions.cs`](../../src/BoxPhone.Infrastructure/Persistence/SecureFilePermissions.cs) & [`DatabaseMaintenanceService.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseMaintenanceService.cs): Strips inherited `BUILTIN\Users`/`Everyone` ACLs on `.db`, `-wal`, `-shm`, and SQLite `VACUUM INTO` backups/restores (Owner + `Administrators` + `SYSTEM` on Windows, `0600` on Unix).
  - [`PipelineExtensions.cs`](../../src/BoxPhone.Server/Hosting/PipelineExtensions.cs), [`.gitignore`](../../.gitignore), & [`.gitattributes`](../../.gitattributes): Returns HTTP `403` on `/backups/`, `*.db*`, `*.sqlite*`, `*.bak`; ignores backup/DB/secret patterns in Git and adds `export-ignore` exclusions for source archives.
  - [`ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs), & [`control-center.js`](../../src/BoxPhone.Server/wwwroot/js/control-center.js): Redacts `secretKey` (`null`, `hasSecret = true`) on list/update, restricts explicit retrieval/rotation (`GET /api/shares/{id}/secret`, `POST /api/shares/{id}/rotate-secret`) to `AdminOnly`, and sets `Cache-Control: no-store` on initial share creation, secret read, secret rotation, and T3 token creation responses.
- **Live DB Verification (No Secrets Exposed):** `boxphone-dev.db CHECK: (1, 1, 0, 0, 1, 0, 0)` (all share & proxy secrets DPAPI-protected, `0` legacy plaintext, `0` empty hashes, `0` templates with `RotateSsaidAndGaid=1`), and all `.db`/`.db-shm`/`.db-wal` ACLs strictly restricted to `NT AUTHORITY\SYSTEM`, `BUILTIN\Administrators`, and current owner.
- **Tests:** `BP012_LegacyPlaintextSecrets_MigrateTransactionally_FailClosedWhenUnavailable_AndRestrictFileAcls`, `BP012_ShareEndpoints_RedactSecretOnListAndUpdate_AndBlockDbDownloads`.

### `BP-013`: Explicit RBAC Policies & Server-Side Device Ownership Enforcement
- **Root Cause:** Endpoints and hubs used generic `.RequireAuthorization()` without role separation or per-device serial ownership enforcement.
- **Fixes Applied:**
  - [`BoxPhoneAuthorization.cs`](../../src/BoxPhone.Shared/Security/BoxPhoneAuthorization.cs) & [`AuthServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs): Defined roles (`admin`, `operator`, `customer`, `t3`), scope claims (`allowed_serials`, `device`, `share_id`, `t3_token_id`, `t3_date_filter`), and policies (`AdminOnly`, `OperatorOrAdmin`, `CustomerScope`, `T3PartnerScope`).
  - [`ApiKeyMiddleware.cs`](../../src/BoxPhone.Server/Auth/ApiKeyMiddleware.cs), [`WsTicketStore.cs`](../../src/BoxPhone.Server/Auth/WsTicketStore.cs), [`SecretGuard.cs`](../../src/BoxPhone.Server/Auth/SecretGuard.cs): Separated `Auth:ApiKey` (`admin`), `Auth:OperatorApiKey` / `Auth:Operators` (`operator` + serial scope), and scoped single-use WS tickets.
  - [`DeviceAccessAuthorizer.cs`](../../src/BoxPhone.Server/Auth/DeviceAccessAuthorizer.cs): Server-side scope enforcement across [`DeviceEndpoints.cs`](../../src/BoxPhone.Server/Api/DeviceEndpoints.cs), [`AuthSessionEndpoints.cs`](../../src/BoxPhone.Server/Api/AuthSessionEndpoints.cs), [`SessionResetEndpoints.cs`](../../src/BoxPhone.Server/Api/SessionResetEndpoints.cs) (including `OperatorOrAdmin` on `/api/devices/batch-reset-session`), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs), [`WorkflowToolEndpoints.cs`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs), [`EndpointExtensions.cs`](../../src/BoxPhone.Server/Hosting/EndpointExtensions.cs), [`DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs), [`TelemetryHub.cs`](../../src/BoxPhone.Server/Hubs/TelemetryHub.cs), [`TelemetryBroadcastService.cs`](../../src/BoxPhone.Server/Services/TelemetryBroadcastService.cs), and [`SignalRTelemetryPublisher.cs`](../../src/BoxPhone.Server/Services/SignalRTelemetryPublisher.cs). Empty-scope `operator` accounts fail closed.
  - Restricted [`AdminDatabaseEndpoints.cs`](../../src/BoxPhone.Server/Api/AdminDatabaseEndpoints.cs), [`ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs), [`ProxyEndpoints.cs`](../../src/BoxPhone.Server/Api/ProxyEndpoints.cs), T3 admin/token routes, order deletes, template/workflow mutations, fleet scans, broadcasts, and APK installs to `AdminOnly`. Isolated Customer Share and T3 partner routes against privilege escalation.
- **Tests:** `BP013_RbacAndDeviceOwnership_EnforcedAcrossRestWebSocketAndSignalR`, `BP013_SignalRHubs_EnforceOperatorDeviceScope_AndRejectUnauthorizedJoinOrControl`.

### `BP-014` & `BP-020`: T3 Delivery Status Separation, Durable History & Idempotent Partner Feedback
- **Root Cause:** `SendDailyReportToT3Async` evaluated `!anyChannelConfigured || ...` as `succeeded = true`, falsely stamping `SyncedToT3 = true` and `Synced` without external channel delivery; partner feedback overwrote `T3ReconcileStatus` without an immutable log or idempotency key.
- **Fixes Applied:**
  - [`ShopeeOrderEntities.cs`](../../src/BoxPhone.Infrastructure/Persistence/Entities/ShopeeOrderEntities.cs) & [`BoxPhoneDbContext.cs`](../../src/BoxPhone.Infrastructure/Persistence/BoxPhoneDbContext.cs): Separated `T3InternalState`, `T3DeliveryState`, and `T3AcknowledgmentState` across canonical tokens (`NotConfigured`, `Pending`, `Delivered`, `Failed`, `Approved`, `Disputed`), adding `T3DeliveryHistories` and `T3ReconcileFeedbacks` (with unique index `(OrderSn, IdempotencyKey)`).
  - [`OrderExportAndT3Service.cs`](../../src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs) & [`ShopeeStatusMapper.cs`](../../src/BoxPhone.Application/Orders/ShopeeStatusMapper.cs): `!anyChannelConfigured` returns `Success = false`, `DeliveryStatus = NotConfigured`, `SyncedToT3 = false`; any partial/total failure returns `Failed` and `SyncedToT3 = false`; only verified delivery sets `Delivered` + `SyncedToT3 = true`; persists `T3DeliveryHistoryEntity` for every attempt.
  - [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs) & [`reconcile.html`](../../src/BoxPhone.Server/wwwroot/reconcile.html): Append-only partner feedback (`IdempotencyKey` deduplication + client UUID generation), keeping external delivery state separate from acknowledgment, plus `/api/orders/t3-deliveries`, `/api/orders/{orderSn}/t3-history`, and `/api/t3/reconcile/{orderSn}/history`.
- **Tests:** `BP014_And_BP020_T3SyncSeparatesStatus_LogsDeliveryAndSupportsIdempotentFeedbackHistory` covering all channel configurations (none, webhook-only fail/ok, telegram-only fail/ok, partial telegram-fail + webhook-ok, both ok, dispute->approve audit trail, and idempotency deduplication).

### `BP-015`: Platform Compliance & Mandatory Confirmation Gates
- **Root Cause:** Default template seeded `RotateSsaidAndGaid = true` (`"Chuẩn CH Play · Chống F00"`), Step 3 invoked identity mutation scripts, and destructive endpoints lacked explicit server-side confirmation checks.
- **Fixes Applied:**
  - Defaulted `RotateSsaidAndGaid = false` across [`SessionResetEntities.cs`](../../src/BoxPhone.Infrastructure/Persistence/Entities/SessionResetEntities.cs), [`DatabaseInitializer.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseInitializer.cs) (and migrated legacy seeded templates), [`SessionResetEndpoints.cs`](../../src/BoxPhone.Server/Api/SessionResetEndpoints.cs) (`400 BadRequest` on `rotateSsaidAndGaid=true`), [`index.html`](../../src/BoxPhone.Server/wwwroot/index.html), and [`control-center.js`](../../src/BoxPhone.Server/wwwroot/js/control-center.js).
  - [`DeviceSessionResetOrchestrator.cs`](../../src/BoxPhone.Application/SessionReset/DeviceSessionResetOrchestrator.cs) & [`SessionResetModels.cs`](../../src/BoxPhone.Application/SessionReset/SessionResetModels.cs): Fail-closed Step 3 error with KillSwitch locked if `RotateSsaidAndGaid` is ever enabled; restricted `ResetPurpose` to `Maintenance`, `PrivacyWipe`, `AuthorizedHandover`.
  - [`DestructiveActionGuard.cs`](../../src/BoxPhone.Server/Auth/DestructiveActionGuard.cs): Enforced `confirmed: true` / `?confirm=true` / `X-Confirm-Destructive: true` on single/batch session resets, DB prune, orders, proxies, shares, templates, T3 tokens, and workflow deletions.
- **Tests:** `BP015_PlatformCompliance_DisablesSpoofingDefaults_AndRequiresDestructiveConfirmations`.

### `BP-016`: Account Assignment History & Historical Order Preservation
- **Root Cause:** Reassigning or clearing `ShopeeAccounts` mutated/removed the single active row with no historical timeline or customer snapshot.
- **Fixes Applied:** Added `ShopeeAccountAssignmentHistoryEntity`, `CustomerName`, and `AssignedUtc` across [`ShopeeOrderEntities.cs`](../../src/BoxPhone.Infrastructure/Persistence/Entities/ShopeeOrderEntities.cs), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs) (`/accounts`, `/accounts/history`), [`OrderCaptureCoordinator.cs`](../../src/BoxPhone.Application/Orders/OrderCaptureCoordinator.cs), and [`DeviceSessionResetOrchestrator.cs`](../../src/BoxPhone.Application/SessionReset/DeviceSessionResetOrchestrator.cs), preserving historical order attribution.
- **Tests:** `BP016_AccountHistory_PreservesTimelineAndHistoricalOrderAttributionAcrossReassignAndReset`.

### `BP-017` & `BP-019`: Shared SQLite Querying, Pagination & Filtered vs Daily Excel Parity
- **Root Cause:** Order listing materialized full-day records into memory via `ToListAsync()` before status filtering/paging, while Excel exports ignored sub-filters (`serial`, `account`, `status`, `search`).
- **Fixes Applied:** Added [`OrderQuerySupport.cs`](../../src/BoxPhone.Application/Orders/OrderQuerySupport.cs) for server-side SQLite filtering, sorting, KPI grouping, and `.Skip/.Take` pagination; unified `/api/orders`, `/api/orders/export-excel`, `/api/t3/reconcile`, and `/api/t3/reconcile/export-excel` cleanly with explicit `scope=filtered` vs `scope=daily` workbook metadata (`Sheet 2 D3:E6`) and filename parity across [`OrderExportAndT3Service.cs`](../../src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs), [`index.html`](../../src/BoxPhone.Server/wwwroot/index.html), and [`control-center.js`](../../src/BoxPhone.Server/wwwroot/js/control-center.js).
- **Tests:** `BP017_And_BP019_OrdersPagination_And_ExcelExport_EnforceIdenticalSqliteFilters`.

### `BP-018` & `BP-021`: 3-State Readiness (`READY`/`DEGRADED`/`NOT_READY`) & Native Dependency Probes
- **Root Cause:** `/health/ready` reported healthy HTTP `200` without formal state distinction or active verification of `OpenCvSharp`, `OnnxRuntime`, `adb`, `scrcpy-server`, or background service registration, and `IsStubMode` returned `false` before initialization.
- **Fixes Applied:** Added [`VisionDependencyProbe.cs`](../../src/BoxPhone.Vision/VisionDependencyProbe.cs), fixed `IsStubMode` in [`YoloOnnxVisionEngine.cs`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs) & [`PaddleOcrOnnxEngine.cs`](../../src/BoxPhone.Vision/PaddleOcrOnnxEngine.cs), exposed `FindScrcpyServerPath` in [`RealDeviceTransportFactory.cs`](../../src/BoxPhone.Application/Services/RealDeviceTransportFactory.cs), and added [`SystemReadinessEvaluator.cs`](../../src/BoxPhone.Server/Services/SystemReadinessEvaluator.cs) powering `/health/ready` and authenticated `/api/system/dependencies` (`OperatorOrAdmin`).
- **Tests:** `BP018_And_BP021_SystemReadiness_DistinguishesReadyDegradedAndNotReady`.

### `BP-022`: Authorized 8-Device Acceptance Suite (`MultiDeviceHardwareAcceptanceTests`)
- **Suite Added:** [`tests/BoxPhone.Tests/Audit/MultiDeviceHardwareAcceptanceTests.cs`](../../tests/BoxPhone.Tests/Audit/MultiDeviceHardwareAcceptanceTests.cs).
- **Verified Behaviors:** Validates 8 concurrent simulated/QA devices (`QA-ACC-01`..`QA-ACC-08`, dedicated QA package `com.example.qaapp` only — zero live Shopee probing) across attachment, hotplug detach/re-attach stability, H.264 IDR/NAL emission, per-device touch/key isolation, dual-operator RBAC isolation (`403` cross-scope), control lock vs customer view/control (`423`/`403`), mid-flight cancellation cleanup, fault KillSwitch isolation, and zero leftover actors/disposals on shutdown.
- **Live Hardware Acceptance Status:** `PARTIAL` (software orchestration & multi-device mock acceptance verified `2/2` passing; live physical Android USB acceptance across 5–10 phones remains `UNVERIFIED` until physical devices and `tools/scrcpy-server.jar` are attached).

---

## 4. Business Requirement Traceability & Shopee OTP Re-Verification

- Full B2, B4, and B5 traceability (including explicit source files, methods, test evidence, functional gaps, policy limits, remediation results, acceptance evidence, and remaining blockers) is recorded in [`B2-B4-B5-TRACEABILITY.md`](B2-B4-B5-TRACEABILITY.md).
- Shopee OTP/`F00`/`F01` re-verification addendum is updated in [`SHOPEE-OTP-INCIDENT.md`](SHOPEE-OTP-INCIDENT.md#L186-L194). BoxPhone application controls are verified via automated tests; external Shopee server-side decisions (`F00`/`F01`/CAPTCHA/rate limits) remain outside application control (`EXTERNAL_RESTRICTION`) and cannot be bypassed or guaranteed against server rejection.

---

## 5. Complete List of Changed and Added Files

- **Modified (44 files):**
  - `.gitignore`, `docs/audit/SHOPEE-OTP-INCIDENT.md`
  - `src/BoxPhone.Application/Orders/`: `OrderCaptureCoordinator.cs`, `OrderDtoMapper.cs`, `OrderExportAndT3Service.cs`, `ShopeeStatusMapper.cs`
  - `src/BoxPhone.Application/Services/`: `RealDeviceTransportFactory.cs`
  - `src/BoxPhone.Application/SessionReset/`: `DeviceSessionResetOrchestrator.cs`, `SessionResetModels.cs`
  - `src/BoxPhone.Infrastructure/Persistence/`: `BoxPhoneDbContext.cs`, `DatabaseInitializer.cs`, `DatabaseMaintenanceService.cs`, `Entities/SessionResetEntities.cs`, `Entities/ShopeeOrderEntities.cs`
  - `src/BoxPhone.Networking/Upstream/`: `ExternalHttpProxy.cs`, `ExternalSocks5Proxy.cs`
  - `src/BoxPhone.Server/Api/`: `AdminDatabaseEndpoints.cs`, `AuthSessionEndpoints.cs`, `Contracts/OrderContracts.cs`, `Contracts/SessionResetContracts.cs`, `DeviceEndpoints.cs`, `OrderEndpoints.cs`, `ProxyEndpoints.cs`, `SessionResetEndpoints.cs`, `ShareEndpoints.cs`, `WorkflowToolEndpoints.cs`
  - `src/BoxPhone.Server/Auth/`: `ApiKeyMiddleware.cs`, `SecretGuard.cs`, `WsTicketStore.cs`
  - `src/BoxPhone.Server/Hosting/`: `AuthServiceExtensions.cs`, `CoreServiceExtensions.cs`, `EndpointExtensions.cs`, `PipelineExtensions.cs`
  - `src/BoxPhone.Server/Hubs/`: `DeviceHub.cs`, `TelemetryHub.cs`
  - `src/BoxPhone.Server/Services/`: `SignalRTelemetryPublisher.cs`, `TelemetryBroadcastService.cs`
  - `src/BoxPhone.Server/wwwroot/`: `index.html`, `js/control-center.js`, `reconcile.html`
  - `src/BoxPhone.Shared/`: `BoxPhone.Shared.csproj`, `Security/SecurityValidation.cs`
  - `src/BoxPhone.Vision/`: `PaddleOcrOnnxEngine.cs`, `YoloOnnxVisionEngine.cs`
- **Added (13 files):**
  - `.gitattributes`
  - `docs/audit/ROUND-2-AUDIT.md`, `docs/audit/B2-B4-B5-TRACEABILITY.md`
  - `src/BoxPhone.Application/Orders/OrderQuerySupport.cs`
  - `src/BoxPhone.Infrastructure/Persistence/LegacySecretMigrator.cs`, `SecureFilePermissions.cs`
  - `src/BoxPhone.Server/Auth/DestructiveActionGuard.cs`, `DeviceAccessAuthorizer.cs`
  - `src/BoxPhone.Server/Services/SystemReadinessEvaluator.cs`
  - `src/BoxPhone.Shared/Security/BoxPhoneAuthorization.cs`
  - `src/BoxPhone.Vision/VisionDependencyProbe.cs`
  - `tests/BoxPhone.Tests/Audit/MultiDeviceHardwareAcceptanceTests.cs`, `Round2AuditRemediationTests.cs`

---

## 6. Outstanding Risks & Mandatory Rollout Gates

1. **Physical Multi-Device Hardware Gate (`UNVERIFIED` Live):** Execute the 5–10 phone QA acceptance protocol against connected USB Android devices running an authorized test application (`0` attached phones during this audit).
2. **External Runtime Assets Missing on Audit Host (`BP-009` / `BP-021`):** Provision checksum-verified `tools/scrcpy-server.jar`, FFmpeg `7.1.x` shared DLLs (`avcodec-61`, `avutil-59`, `swscale-8`), and ONNX weights (`models/yolov8n_ui.onnx`, `models/paddleocr_rec.onnx`) so `/health/ready` transitions from `DEGRADED` to `READY`.
3. **Production Secret Provisioning & TLS Termination (`BP-003` / `BP-012` / `BP-013`):** Configure non-placeholder `Jwt__Key`, `Auth__ApiKey`, `Auth__OperatorApiKey`, and `T3Integration__WebhookSecret` via `appsettings.Production.json` or environment variables behind TLS before using `Start-BoxPhone-Production.bat`. Run under a fixed Windows account due to DPAPI `CurrentUser` binding.
4. **Online NuGet Vulnerability Verification (`PartialChain`):** Re-run `dotnet list BoxPhone.slnx package --vulnerable --include-transitive` in an environment with intact NuGet TLS trust to confirm exit code `0` online.
5. **Shopee Policy Boundary (`EXTERNAL_RESTRICTION`):** `RootTProxyBootstrapper` kernel redirection and UHID inputs remain present for authorized remote maintenance; operators must never disable `ShopeeAuthSessionManager` automation locks or bypass CAPTCHA/verification prompts.
