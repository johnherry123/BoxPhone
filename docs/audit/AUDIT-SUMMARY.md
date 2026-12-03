# BoxPhone — Full Project Audit & Remediation Summary

- **Repository**: `https://github.com/johnherry123/BoxPhone`
- **Audited Baseline Commit**: `16e48c7` (`add new algorihm login shope otp`, branch `main`)
- **Runtime / Toolchain**: `.NET SDK 10.0.402` (`net10.0`, Windows `10.0.26200` `win-x64`, Runtime `Microsoft.NETCore.App 10.0.13` / `Microsoft.AspNetCore.App 10.0.13`)
- **Deliverable Index**:
  - [PROJECT-COVERAGE.md](PROJECT-COVERAGE.md) — Audit & test coverage matrix across all 8 `src/`, `tests/`, and 3 `tools/` projects + baseline vs. final Cobertura metrics
  - [SECURITY-FINDINGS.md](SECURITY-FINDINGS.md) — P0/P1/P2 security findings, dependency CVE resolution, secrets, SSRF, leases, crypto & DPAPI
  - [AUTHENTICATION-SAFETY.md](AUTHENTICATION-SAFETY.md) — Shopee OTP login lifecycle, `F00`/`F01` factual boundaries, workflow/rotation interlocks, platform policy evaluation
  - [ROOT-CAUSE-ANALYSIS.md](ROOT-CAUSE-ANALYSIS.md) — End-to-end root causes (`BP-001`..`BP-011`, Vision calibration/dispose race, concurrency, SQLite backup/ops)
  - [FIX-CHANGELOG.md](FIX-CHANGELOG.md) — Exact code, build, script, and CI changes implemented directly in the repository
  - [TEST-REPORT.md](TEST-REPORT.md) — Baseline vs. final test runs, new regression tests, architecture tests, coverage deltas
  - [PRODUCTION-READINESS.md](PRODUCTION-READINESS.md) — Production go/no-go gate, configuration checklist, backup/restore & health verification
  - [REMAINING-RISKS.md](REMAINING-RISKS.md) — Unresolved architectural debt, manual binary/model prerequisites, platform policy risks
  - [SHOPEE-OTP-INCIDENT.md](SHOPEE-OTP-INCIDENT.md) — Remote Android Control -> Shopee OTP login (`F00`) incident audit, sequence diagram, error matrix & verification
  - Related deep-dive Shopee OTP docs: [shopee-authentication/](shopee-authentication/00-EXECUTIVE-SUMMARY.md)

---

## Executive Verdict

BoxPhone is a multi-project `.NET 10` Android device management and automation platform combining raw TCP ADB (`AdbSmartSocketClient`), patched `scrcpy 5.0.1` UHID/H.264 transport, Zero-Leak proxy/TProxy networking (`HardKillSwitch`, `IpAuditorService`), ONNX/FFmpeg vision inspection, SQLite WAL persistence, and an ASP.NET Core / SignalR / WebSocket studio UI.

At baseline commit `16e48c7`:
- Core Shopee OTP session gating (`ShopeeAuthSessionManager`) and basic secret guards existed, but **3 high/critical NuGet transitive vulnerabilities** were hidden globally via `<NoWarn>NU1902;NU1903</NoWarn>` (`BP-001`),
- `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` and `<LangVersion>preview</LangVersion>` were enabled across nearly every project (`BP-011`),
- Multi-operator and Customer Share screen controls had **no exclusive device lock**, enabling conflicting touches/keys/OTP inputs (`SEC-001`),
- `WorkflowToolEndpoints` (`/api/workflow-tools/run`) and SignalR `DeviceHub` bypassed `ShopeeAuthSessionManager.IsAutomationBlocked` during OTP/F00 states (`AUTH-001`),
- Customer share `SecretKey` values were stored in plaintext in SQLite (`SEC-002`) and `/api/shares/viewer-config` lacked full SSRF host/metadata blocking (`SEC-003`),
- `H264FrameDecoder` had a `CancellationTokenSource` disposal race (`VIS-001`), `PaddleOcrOnnxEngine` returned uncalibrated raw logits instead of softmax confidence (`VIS-002`), and no automated backup/restore/prune maintenance or CI workflow existed (`BP-006`, `OPS-001`).

After direct code remediation across `Directory.Build.props`, 8 source/build projects, operational scripts, CI, and regression tests:
- **Zero vulnerable NuGet packages** across all 12 projects in `BoxPhone.slnx`.
- **Clean Release build** with `-warnaserror`: `0 Warning(s), 0 Error(s)`.
- **All 479 unit, integration, concurrency, architecture, vision, auth, incident, and DB maintenance tests pass** (`Failed: 0, Passed: 479, Skipped: 0`).
- **Overall Cobertura coverage** increased from **55.34% line / 42.35% branch** to **58.75% line / 45.00% branch**, with `BoxPhone.Vision` rising **+11.26 percentage points** (`25.64% -> 36.90%`) and `BoxPhone.Server` rising **+7.00 percentage points** (`58.52% -> 65.52%`).

**Production Readiness**: **Conditional GO (Hardened for Controlled Staging / Production Rollout)**. Automated CI, dependency hygiene, secret guards, device control leases, SQLite online backup/restore, bounded logs, and health probes are in place; Production deployment still requires supplying out-of-band secrets (`Jwt:Key`, `Auth:ApiKey`, `T3Integration:WebhookSecret`), verified `tools/` native assets (`scrcpy-server.jar`, FFmpeg `7.1.x` DLLs if Vision decoding is required), and operator sign-off to disable rooted Android identity spoofing (`RotateSsaidAndGaid`) where Shopee ToS compliance is required.

---

## Preliminary Findings Verification Matrix (`BP-001` .. `BP-011`)

| ID | Statement | Verification Result | Severity | Status After Remediation |
|---|---|---|---|---|
| `BP-001` | `Directory.Build.props` suppresses `NU1902` and `NU1903` | **Confirmed** on `16e48c7`; hid 3 vulnerable transitive NuGet packages (`SQLitePCLRaw.lib.e_sqlite3 2.1.11`, `System.Security.Cryptography.Pkcs 9.0.0`, `System.Security.Cryptography.Xml 9.0.0`) | **P0** | **Verified Fixed** (`NU1902`/`NU1903` removed; `NuGetAudit` enabled; 0 vulnerable packages across 12 projects) |
| `BP-002` | `Start-BoxPhone.bat` defaults to `Development` | **Confirmed** (`Start-BoxPhone.bat:11`) | **P1** | **Mitigated** (kept `Development` default for local workstation startup + added `--production` flag & dedicated `Start-BoxPhone-Production.bat` failing closed without prod secrets) |
| `BP-003` | Default webhook secret & production auth configuration | **Confirmed** (`appsettings.json` placeholders, `AuthServiceExtensions.cs` lacked explicit `RequireSignedTokens`/`RequireExpirationTime`/`ValidateLifetime` + optional issuer/audience) | **P0** | **Verified Fixed** (`SecretGuard` active in non-Dev/non-test; explicit lifetime/signed token enforcement & optional `ValidIssuer`/`ValidAudience` added; T3 webhook refuses placeholder secrets) |
| `BP-004` | Unbounded server restart loop in `Start-BoxPhone.bat` | **Confirmed** (`Start-BoxPhone.bat:54-57` infinite `:loop`) | **P1** | **Verified Fixed** (`MAX_RESTARTS=5` crash cap; exits cleanly on code `0`; halts on repeated failure) |
| `BP-005` | `taskkill /F` can bypass graceful shutdown | **Confirmed** (`Start-BoxPhone.bat:16-18` waited only 2s vs 5s host stop timeout + `RadioRestoreService`) | **P1** | **Verified Fixed** (polls graceful termination up to 12s before fallback force kill) |
| `BP-006` | Missing automated CI/CD | **Confirmed** (no `.github/workflows` on `16e48c7`) | **P1** | **Verified Fixed** (added [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) running restore, NuGet vulnerability gate, `-warnaserror` Release build, full tests + Cobertura upload) |
| `BP-007` | `DeviceSessionResetOrchestrator` is oversized (SRP violation) | **Confirmed** (`1,269` lines combining orchestration, DB queries, shell builders, progress events) | **P2** | **Evaluated — Deferred Safely** (flagged in `REMAINING-RISKS.md` as structural debt; no behavior rewrite done without justification per audit rules) |
| `BP-008` | Server API accesses `BoxPhoneDbContext` directly | **Confirmed** (`DeviceEndpoints`, `ProxyEndpoints`, `OrderEndpoints`, `ShareEndpoints`, `WorkflowToolEndpoints`) | **P2** | **Evaluated — Partial Mitigation** (pragmatic Vertical Slice pattern acceptable for read/CRUD; maintenance operations extracted to `DatabaseMaintenanceService`) |
| `BP-009` | Vision depends on native DLLs & manual installation | **Confirmed** (`FFmpeg.AutoGen 7.1.1` requires external FFmpeg `7.1.x` DLLs absent in git; silent stub fallback) | **P1** | **Mitigated** (added `H264FrameDecoder.IsStubMode` & `IsFfmpegAvailable`, surfaced live status in `/health/ready`, fixed dispose race, added checksum warning in `tools/README.md`) |
| `BP-010` | `tools/README.md` & `.gitignore` inconsistent | **Confirmed** (`tools/README.md` claimed `scrcpy-server.jar` and `sockstun.apk` were git-tracked while `.gitignore` ignored them and omitted `tools/apks/`) | **P2** | **Verified Fixed** (reconciled [`tools/README.md`](../../tools/README.md) accurately with `.gitignore` and disk layout) |
| `BP-011` | `LangVersion` preview & `AllowUnsafeBlocks` in Server/projects | **Confirmed** (`preview` in 11 `.csproj` files; `AllowUnsafeBlocks` in 10 projects although only `BoxPhone.Vision` uses unsafe pointers) | **P1** | **Verified Fixed** (removed `<LangVersion>preview</LangVersion>` everywhere; removed `AllowUnsafeBlocks` everywhere except `BoxPhone.Vision.csproj`; converted DPAPI P/Invoke in `SecurityValidation.cs` to safe `[DllImport]`) |
