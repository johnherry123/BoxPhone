# Root Cause Analysis (`BP-001`..`BP-011` & Functional Defects)

Every root cause below is grounded directly in audited source files and reproduced/verified via builds or automated tests.

---

## 1. Supply-Chain & Build Hygiene (`BP-001`, `BP-011`, `BP-006`)

### `BP-001` — Global NuGet Advisory Suppression Masking Real Cryptographic & Native CVEs
- **Root Cause**: `<NoWarn>$(NoWarn);NU1902;NU1903</NoWarn>` in `Directory.Build.props` suppressed NuGet vulnerability auditing at restore/build time across all 12 projects, hiding 3 vulnerable transitive dependencies pulled in by `Microsoft.EntityFrameworkCore.Sqlite 10.0.0` / `Design 10.0.0`:
  - `SQLitePCLRaw.lib.e_sqlite3 2.1.11`
  - `System.Security.Cryptography.Pkcs 9.0.0`
  - `System.Security.Cryptography.Xml 9.0.0`
- **Why Naive Fix Fails**: Simply upgrading `Microsoft.EntityFrameworkCore.Sqlite` to `10.0.15` introduces `NU1605` package downgrade errors because sibling assemblies (`BoxPhone.Application`, `BoxPhone.Server`) reference `Microsoft.Extensions.*.Abstractions 10.0.0`.
- **Root Fix**: Keep EF Core packages aligned at `10.0.0` while directly pinning patched transitive leaf packages (`SQLitePCLRaw.lib.e_sqlite3 2.1.14`, `System.Security.Cryptography.Pkcs 10.0.15`, `System.Security.Cryptography.Xml 10.0.15`) in `BoxPhone.Infrastructure.csproj`, and replace `NoWarn` with `<NuGetAudit>true</NuGetAudit>` / `<NuGetAuditLevel>moderate</NuGetAuditLevel>` / `<NuGetAuditMode>all</NuGetAuditMode>`.

### `BP-011` — Over-Broad `AllowUnsafeBlocks` and `LangVersion=preview`
- **Root Cause**: `AllowUnsafeBlocks` was copy-pasted into 10 `.csproj` files (including `BoxPhone.Server`, `BoxPhone.Shared`, `BoxPhone.Application`, and harnesses), though only `BoxPhone.Vision` handles raw FFmpeg pointers, and `BoxPhone.Shared` only needed P/Invoke for `CryptProtectData` / `CryptUnprotectData` (which had used `[LibraryImport]` requiring `/unsafe`).
- **Root Fix**: Switched `SecurityValidation.DpapiNative` to safe `[DllImport]` with `Marshal.GetLastWin32Error()`, removed `AllowUnsafeBlocks` from 9 non-Vision projects, and removed `<LangVersion>preview</LangVersion>` across all 11 projects so production targets LTS C# semantics cleanly.

### `BP-006` — Missing CI/CD Verification Pipeline
- **Root Cause**: Repository contained zero workflow automation (`.github/workflows` missing). Build regressions, compiler warnings, transitive CVEs, and test failures could land on `main` undetected.
- **Root Fix**: Created [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) gating PRs and pushes to `main` on clean restore, NuGet vulnerability scan failure, `-warnaserror` Release build, and full xUnit + Coverlet coverage execution.

---

## 2. Authentication & Device Control Concurrency (`AUTH-001`..`003`, `SEC-001`..`003`)

### `AUTH-001` / `AUTH-002` — Multi-Entrypoint Guard Drift Between `DeviceEndpoints`, `WorkflowToolEndpoints` & `DeviceHub`
- **Root Cause**: When `ShopeeAuthSessionManager` was introduced on `16e48c7`, the automation-block guard (`IsAutomationBlocked`) and OTP proxy-pin check (`IsAuthSessionActive`) were wired into `DeviceEndpoints` (`POST /{serial}/workflow/start`, `/{serial}/rotate-ip`, `/broadcast/rotate-ip`), **but omitted** from:
  1. `WorkflowToolEndpoints` (`POST /api/workflow-tools/run`), which dispatches workflows across lists of devices; and
  2. SignalR `DeviceHub` (`StartWorkflow`, `TriggerIpRotation`), which talks directly to `DeviceActorSupervisor`.
- **Failure Scenario**: Operator starts an interactive Shopee OTP session or Vision flags `F00`; meanwhile a studio page/script calls `/api/workflow-tools/run` or SignalR `StartWorkflow`/`TriggerIpRotation`, force-stopping Shopee or rotating IP mid-OTP and exacerbating session invalidation / risk flags.
- **Root Fix**: Enforced identical `IsAutomationBlocked` / `IsAuthSessionActive` checks in both `WorkflowToolEndpoints` and `DeviceHub` (plus `SecurityValidation.IsValidDeviceSerial` validation on every entrypoint).

### `SEC-001` / `AUTH-003` — Shared Physical Device Control Race Conditions
- **Root Cause**: Multiple operators (`DeviceEndpoints`, `DeviceHub`, `/ws/stream/{serial}`) and remote Customer Share viewers (`/ws/customer/{id}/{serial}`, `/api/customer/{id}/action/{serial}`) dispatched touches, keys, clipboard text, and URL intents directly to `ScrcpyControlRegistry` / `DeviceActorSupervisor` with zero exclusivity leases.
- **Failure Scenario**: While Operator A enters sensitive verification input or fixes a login prompt, Operator B or an authorized Customer Share viewer simultaneously taps or injects keys onto the same phone.
- **Root Fix**: Added `DeviceControlLeaseManager` (in-memory per-device exclusive lease with TTL, explicit takeover, and release) enforced across REST (`423 Locked`), Customer Share (`423 Locked`), SignalR (`HubException`), and WebSocket binary control packet dispatching.

### `DEV-001` — Flaky Real-Time Timer Cancellation Test in `Batch4AndroidTests`
- **Root Cause**: During full parallel Release coverage runs under Coverlet, `ScrcpyControlSocket_IgnoresNonFiniteTouchAndReleasesKeyOnCancel` raced a wall-clock `CancellationTokenSource(15ms)` timer against `PressBackAsync` (`Task.Delay(50ms)`). Windows `15.6ms` timer quantization + Coverlet instrumentation/CPU contention allowed `Task.Delay(50ms)` to settle on the same timer sweep before `cts2(15ms)` fired, causing intermittent failure under load (`[354 ms] Failed`).
- **Root Fix**: Replaced the wall-clock `15ms` race in the test with `CancelOnFlushStream` (`FlushAsync` deterministically cancels the `CancellationTokenSource` immediately after `KeyDown` flushes), validating exact `OperationCanceledException` + `finally` `KeyUp` emission without flaky host timing sensitivity.

### `DEV-002` — Unsynchronized `Task.Delay(600)` Mailbox Race in `SessionStateMachineTests`
- **Root Cause**: `SessionRotationOrderTests.IpRotation_KillSwitchEngaged_BeforeProxyRotate` (and `IpRotation_RotateFails_KillSwitchNeverReleased`) awaited a blind `Task.Delay(600)` after `actor.PostAsync(...)` while mutating an unlocked `List<string> callLog`. Under full parallel test load, ThreadPool scheduling exceeded `600ms`, leaving `callLog` empty (`ksIdx == -1`).
- **Root Fix**: Synchronized completion via `TaskCompletionSource` (`RunContinuationsAsynchronously`) inside the `RotateIpAsync` mock and guarded `callLog` writes under `lock (callLog)`.

---

## 3. Vision Reliability (`BP-009`, `VIS-001`, `VIS-002`)

### `VIS-001` — `H264FrameDecoder` CancellationTokenSource Disposal Race
- **Root Cause**: In `H264FrameDecoder`, `Start()` passed `_cts.Token` inside a lambdas capture (`Task.Run(() => DecodeLoopAsync(_cts.Token))`), while `DisposeAsync()` disposed `_cts` *before* awaiting `_decodeLoop`, creating an intermittent `ObjectDisposedException` window during rapid device detach/reconnect cycles. Also `_stubMode` was private, hiding degraded FFmpeg absence from health checks.
- **Root Fix**: Captured `CancellationToken ct = _cts.Token;` locally before `Task.Run`, awaited `_decodeLoop` completion before disposing `_cts` cleanly in `DisposeAsync()`, and exposed public `IsStubMode` + `static IsFfmpegAvailable`.

### `VIS-002` — Uncalibrated Raw Logits in `PaddleOcrOnnxEngine.DecodeCtcGreedy`
- **Root Cause**: `DecodeCtcGreedy` summed raw unnormalized ONNX output logits as `MeanConfidence` instead of computing softmax probabilities, producing confidence scores outside `[0, 1]` and failing to suppress low-probability noise timesteps (`< 0.35`).
- **Root Fix**: Added numerically stable per-timestep Softmax normalization (`Math.Exp(Math.Clamp(logit - maxLogit, -40f, 0f))`) and `MinTokenConfidence = 0.35f` token gating.

---

## 4. Database, Logging & Process Supervision (`BP-002`, `BP-004`, `BP-005`, `OPS-001`, `SEC-004`)

### `OPS-001` — Unbounded Serilog Growth & Missing Live SQLite Maintenance
- **Root Cause**: Serilog `.WriteTo.File(...)` had zero `fileSizeLimitBytes` / `retainedFileCountLimit` bounds, and no utility existed to verify WAL integrity, produce consistent hot backups, safely restore from backup, or prune unbounded `IpHistory`, `SessionResetAudits`, and expired share/T3 tokens.
- **Root Fix**: Configured bounded Serilog rolling (`50 MB` max size, `30` retained files), added `DatabaseMaintenanceService` (`VACUUM INTO $dest` + pre/post `PRAGMA integrity_check` + `SqliteConnection.ClearAllPools()` + transactional retention pruning), exposed authenticated `/api/admin/database/{integrity,backup,prune}`, and added `/health/live` & `/health/ready`.

### `BP-004` / `BP-005` — Supervisor Crash Loop & Abrupt `taskkill /F`
- **Root Cause**: `Start-BoxPhone.bat` restarted infinitely on fatal startup failures (making misconfigured Production loops burn CPU/disk logs) and waited only `2s` before running `taskkill /F`, truncating `DeviceFleetManager` graceful shutdown (`5s`) and `RadioRestoreService` mobile-radio restoration.
- **Root Fix**: Extended graceful wait polling up to `12s` before `taskkill /F`, added `MAX_RESTARTS=5` crash-loop guard exiting on clean code `0` or persistent failure, and added dedicated `Start-BoxPhone-Production.bat`.

### `SEC-004` — Webhook Replay Exposure on Partner T3 Exports
- **Root Cause**: T3 partner webhook payloads signed by `X-BoxPhone-Signature-256` lacked a per-delivery unique identifier (`deliveryId`) and timestamp (`sentAtUtc` / `X-BoxPhone-Timestamp`) needed by receivers to reject replayed requests.
- **Root Fix**: Added `deliveryId` and `sentAtUtc` directly inside the HMAC-signed JSON body alongside `X-BoxPhone-Delivery-Id` and `X-BoxPhone-Timestamp` headers.
