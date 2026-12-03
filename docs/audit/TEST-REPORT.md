# Test & Verification Report

All checks reported below were executed **after the final code and test edit** on `.NET SDK 10.0.402` (`net10.0`, Windows `win-x64`). Zero tests were disabled, skipped, or weakened; no tests run against live Shopee accounts.

---

## 1. Command Execution Summary

| Check Command | Scope | Outcome | Details |
|---|---|---|---|
| `dotnet restore BoxPhone.slnx` | All 12 projects in solution | **PASS** | Exit code `0`; all NuGet assets restored cleanly |
| `dotnet list BoxPhone.slnx package --vulnerable --include-transitive` | Direct + transitive packages across all 12 projects | **PASS** | **0 vulnerable packages** reported across all 12 projects |
| `dotnet build BoxPhone.slnx -c Release --no-restore -warnaserror` | Full 8 `src/` + 3 `tools/` + 1 `tests/` projects | **PASS** | **0 Warning(s), 0 Error(s)** (`6.62s` final run) |
| `dotnet test tests/BoxPhone.Tests/BoxPhone.Tests.csproj -c Release --no-build --collect:"XPlat Code Coverage"` | Complete unit, integration, architecture, auth, vision, concurrency, incident & audit suites | **PASS** | **Total: 479, Passed: 479, Failed: 0, Skipped: 0** (`21s`; overall **`58.75%` line / `45.00%` branch**) |
| `dotnet test tests/BoxPhone.Tests/BoxPhone.Tests.csproj -c Release --no-build` *(back-to-back clean run)* | Complete suite reproducibility verification | **PASS** | **Total: 479, Passed: 479, Failed: 0, Skipped: 0** (`19s`) |
| Targeted re-verification (`FullAuditRemediationTests \| ShopeeAuthLifecycleTests \| ArchitectureTests`) | Architecture + Shopee Auth + Baseline Audit regressions | **PASS** | **Total: 50, Passed: 50, Failed: 0, Skipped: 0** (`4s`) |

---

## 2. Baseline vs. Final Comparison

| Metric | Baseline (`16e48c7`) | Final (Post-Incident & Audit Remediation) | Delta |
|---|---|---|---|
| Known NuGet transitive vulnerabilities | **3** (masked by `NU1902`/`NU1903` `NoWarn`) | **0** (`NuGetAudit=true`, `moderate+`) | **-3 CVEs** |
| Projects with `AllowUnsafeBlocks=true` | 10 of 11 | **1 of 11** (`BoxPhone.Vision` only) | **-9 projects** |
| Projects with `LangVersion=preview` | 11 of 11 | **0 of 11** | **-11 projects** |
| Automated CI workflow | None | `.github/workflows/ci.yml` | **Added** |
| Total executed xUnit cases | 463 | **479** | **+16 new tests** |
| Failed / Skipped tests | 0 / 0 *(intermittent timer/mailbox races in `Batch4AndroidTests`, `SessionStateMachineTests`, and `ActorTests` eliminated)* | **0 / 0** (2/2 consecutive passes) | **0** |
| **Overall Line Coverage (`src/`)** | 55.34% | **58.75%** | **+3.41%** |
| **Overall Branch Coverage (`src/`)** | 42.35% | **45.00%** | **+2.65%** |

---

## 3. Cobertura Code Coverage Breakdown by Project

Source XML: `TestResults/baseline/.../coverage.cobertura.xml` vs. final `TestResults/incident/.../coverage.cobertura.xml` (`task-1045`).

| Assembly | Baseline Line % | Baseline Branch % | Final Line % | Final Branch % |
|---|---|---|---|---|
| `BoxPhone.Infrastructure` | 97.34% | 88.46% | **95.69%** | **78.37%** |
| `BoxPhone.Runtime` | 78.51% | 69.82% | **78.51%** | **69.82%** |
| `BoxPhone.Shared` | 74.76% | 62.36% | **74.47%** | **62.36%** |
| `BoxPhone.Server` | 58.52% | 26.37% | **65.52%** | **35.54%** |
| `BoxPhone.Application` | 57.45% | 47.33% | **60.30%** | **48.67%** |
| `BoxPhone.Networking` | 41.96% | 32.19% | **41.96%** | **32.19%** |
| `BoxPhone.Android` | 39.17% | 29.80% | **40.13%** | **30.65%** |
| `BoxPhone.Vision` | 25.64% | 30.43% | **36.90%** | **39.83%** |

---

## 4. Test Suites & Audit Case Inventory

New cases in [`FullAuditRemediationTests.cs`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs):
1. `BuildConfig_EnablesNuGetAudit_AndScopesUnsafeToVisionOnly` — Enforces `BP-001` & `BP-011` build hygiene.
2. `DeviceControlLeaseManager_EnforcesExclusiveLock_Takeover_AndTtlExpiry` — Concurrency lease acquisition, `423` rejection, `409` wrong-holder release rejection, force takeover, and deterministic clock TTL expiry.
3. `ControlLock_Api_BlocksConcurrentOperatorAndCustomerShare_UntilReleased` — End-to-end HTTP integration across `POST /api/devices/{serial}/control-lock`, competing operator `/paste` & `/key`, competing Customer Share `/action`, and `DELETE` release.
4. `WorkflowToolRun_And_DeviceHub_BlockExecution_WhenAuthSessionBlockedOrSerialInvalid` — Proves `/api/workflow-tools/run` (`409` / `400`) and SignalR `DeviceHub` (`HubException`) cannot bypass `ShopeeAuthSessionManager` OTP / `F00` automation locks or invalid serials.
5. `ShareEndpoints_EncryptSecretAtRest_EnforceViewerSsrfGuard_AndValidateSerials` — Verifies SQLite `SecretKey` holds `dpapi:v1:` ciphertext while guest `/manifest` and admin unprotect succeed, plus `javascript:` & `169.254.169.254` SSRF blocks and order serial checks.
6. `DatabaseMaintenance_CreatesVerifiedBackup_RejectsCorruptBackup_Restores_AndPrunes` — Tests real SQLite WAL `PRAGMA quick_check`, online `VACUUM INTO`, corrupt backup rejection before touching live DB, clean restore, and transactional pruning.
7. `PaddleOcrOnnxEngine_DecodeCtcGreedy_UsesCalibratedSoftmaxConfidence_AndDropsNoise` — Verifies calibrated probability normalization `[0..1]` and `0.35f` threshold filtering on synthetic logits.
8. `H264FrameDecoder_RapidStartAndDispose_CompletesWithoutObjectDisposedException` — Stress-loops `Start()` + immediate `DisposeAsync()` 20 times checking `IsStubMode == !IsFfmpegAvailable`.
9. `OrderExportWebhook_IncludesDeliveryId_Timestamp_AndValidHmacSignature` — Verifies `deliveryId`, `sentAtUtc`, `X-BoxPhone-Delivery-Id`, `X-BoxPhone-Timestamp`, and `X-BoxPhone-Signature-256` cryptographic integrity.
10. `HealthProbes_And_AdminDatabaseEndpoints_ReportIntegrityAndSupportBackup` — Verifies `/health/live`, `/health/ready` readiness metadata, and `401 Unauthorized` / `200 OK` auth gating on `/api/admin/database/integrity`.
