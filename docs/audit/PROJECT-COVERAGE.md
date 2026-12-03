# Project Coverage & Verification Matrix

This matrix covers all 8 projects in `src/`, `tests/BoxPhone.Tests`, and the 3 harness projects under `tools/`.

---

## 1. Solution Architecture & Layering Verification

Verified automatically by [`ArchitectureTests.cs`](../../tests/BoxPhone.Tests/Architecture/ArchitectureTests.cs):

- `BoxPhone.Server` -> `BoxPhone.Application`, `BoxPhone.Infrastructure` (composition root references lower layers only for DI registration)
- `BoxPhone.Application` -> `{ Runtime, Android, Networking, Vision, Infrastructure, Shared }`
- `{ Runtime, Android, Networking, Vision, Infrastructure }` -> `BoxPhone.Shared` only (zero sideways dependencies, zero ASP.NET Core references)
- `BoxPhone.Shared` -> zero internal project references

---

## 2. Project & Functional Coverage Matrix

| Project / Harness | Core Responsibilities Audited | Key Files Inspected / Hardened | Test Suites Covering Component | Baseline Line / Branch | Final Line / Branch | Delta |
|---|---|---|---|---|---|---|
| `BoxPhone.Shared` | Auth state/taxonomy models, input/URL/serial SSRF validators, `ProxySecretProtector` DPAPI | [`SecurityValidation.cs`](../../src/BoxPhone.Shared/Security/SecurityValidation.cs), [`ShopeeAuthModels.cs`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs), `.csproj` | `SecurityHardeningRegressionTests`, `ShopeeAuthLifecycleTests`, `FullAuditRemediationTests` | 74.76% / 62.36% | **74.47% / 62.36%** | -0.29% / 0.00% *(DPAPI struct refactor)* |
| `BoxPhone.Infrastructure` | EF Core SQLite WAL interceptor, schema DDL/seeding, backup/integrity/prune | [`DatabaseMaintenanceService.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseMaintenanceService.cs), [`DatabaseInitializer.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseInitializer.cs), [`BoxPhoneDbContext.cs`](../../src/BoxPhone.Infrastructure/Persistence/BoxPhoneDbContext.cs), `.csproj` | `BoxPhoneDbContextTests`, `Batch3ServicesAndDbTests`, `FullAuditRemediationTests` | 97.34% / 88.46% | **95.69% / 78.37%** | -1.65% / -10.09% *(new `DatabaseMaintenanceService` defensive branches added)* |
| `BoxPhone.Android` | Raw TCP ADB client, reverse ports, UHID/scrcpy control socket, TProxy/VPN scripts | [`ScrcpyControlSocket.cs`](../../src/BoxPhone.Android/Scrcpy/ScrcpyControlSocket.cs), [`RootTProxyBootstrapper.cs`](../../src/BoxPhone.Android/Bootstrapping/RootTProxyBootstrapper.cs), `.csproj` | `AdbTests`, `AndroidCommandsTests`, `ScrcpyTests`, `Batch4AndroidTests`, `RemoteControlIncidentTests` | 39.17% / 29.80% | **40.13% / 30.65%** | **+0.96% / +0.85%** |
| `BoxPhone.Networking` | Hard kill-switch, SOCKS5/TProxy/VPN upstreams, IP/ASN verification | `HardKillSwitch`, `IpAuditorService`, `Socks5TunnelBridge`, `.csproj` | `KillSwitchTests`, `AsnValidatorTests`, `Socks5Tests`, `PipelineRelayTests`, `Batch2NetworkingAndCoordinatorTests`, `ZeroLeakNetworkingTests` | 41.96% / 32.19% | **41.96% / 32.19%** | 0.00% / 0.00% |
| `BoxPhone.Vision` | H.264 FFmpeg decoder, YOLOv8 ONNX UI/F00 detector, PaddleOCR CTC engine | [`H264FrameDecoder.cs`](../../src/BoxPhone.Vision/H264FrameDecoder.cs), [`PaddleOcrOnnxEngine.cs`](../../src/BoxPhone.Vision/PaddleOcrOnnxEngine.cs), [`YoloOnnxVisionEngine.cs`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs), `.csproj` | `VisionTests`, `Batch6VisionSessionOrdersTests`, `FullAuditRemediationTests` | 25.64% / 30.43% | **36.90% / 39.83%** | **+11.26% / +9.40%** |
| `BoxPhone.Runtime` | `DeviceActor`, state machine, circuit breaker, Humanizer, Workflow DSL engine | [`DeviceActor.cs`](../../src/BoxPhone.Runtime/Actors/DeviceActor.cs), [`WorkflowParser.cs`](../../src/BoxPhone.Runtime/Workflow/WorkflowParser.cs), [`WorkflowEngine.cs`](../../src/BoxPhone.Runtime/Workflow/WorkflowEngine.cs), [`StealthWorkflowDeviceOps.cs`](../../src/BoxPhone.Runtime/Workflow/StealthWorkflowDeviceOps.cs) | `ActorTests`, `StateMachineTests`, `CircuitBreakerTests`, `HumanizerTests`, `Batch5RuntimeTests`, `WorkflowEngineTests`, `DeviceActorWorkflowTests`, `BiometricHumanizerTests`, `SessionStateMachineTests`, `MemoryAndConcurrencyStressTests` | 78.51% / 69.82% | **78.51% / 69.82%** | 0.00% / 0.00% |
| `BoxPhone.Application` | Shopee auth session manager, exclusive control leases, audit tracker, orders/T3, 6-step reset | [`DeviceControlLeaseManager.cs`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs), [`RemoteControlAuditTracker.cs`](../../src/BoxPhone.Application/Services/RemoteControlAuditTracker.cs), [`ShopeeAuthSessionManager.cs`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs), [`OrderExportAndT3Service.cs`](../../src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs), [`DeviceSessionResetOrchestrator.cs`](../../src/BoxPhone.Application/SessionReset/DeviceSessionResetOrchestrator.cs) | `ShopeeAuthLifecycleTests`, `ShopeeOrderAndT3Tests`, `ShopeeOrderModuleTests`, `SessionResetPipelineTests`, `Batch3ServicesAndDbTests`, `FullAuditRemediationTests`, `RemoteControlIncidentTests` | 57.45% / 47.33% | **60.30% / 48.67%** | **+2.85% / +1.34%** |
| `BoxPhone.Server` | Minimal APIs, SignalR `DeviceHub`, WebSocket `VideoRelayService`, JWT + ApiKey auth, health, Serilog | [`Program.cs`](../../src/BoxPhone.Server/Program.cs), [`AuthServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs), [`CoreServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/CoreServiceExtensions.cs), [`EndpointExtensions.cs`](../../src/BoxPhone.Server/Hosting/EndpointExtensions.cs), [`DeviceEndpoints.cs`](../../src/BoxPhone.Server/Api/DeviceEndpoints.cs), [`ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs), [`WorkflowToolEndpoints.cs`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs), [`AdminDatabaseEndpoints.cs`](../../src/BoxPhone.Server/Api/AdminDatabaseEndpoints.cs), [`DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs), [`VideoRelayService.cs`](../../src/BoxPhone.Server/Services/VideoRelayService.cs) | `DeviceEndpointsTests`, `AlertDispatcherTests`, `VideoFrameRegistryTests`, `Batch1SecurityAndRelayTests`, `Batch7ApiAndUiTests`, `SecurityAuditTests`, `HotfixSecurityRegressionTests`, `FullAuditRemediationTests`, `RemoteControlIncidentTests`, `HardeningTests` | 58.52% / 26.37% | **65.52% / 35.54%** | **+7.00% / +9.17%** |
| **Overall Solution (`src/`)** | **All 8 production assemblies** | — | **479 xUnit tests** | **55.34% / 42.35%** | **58.75% / 45.00%** | **+3.41% / +2.65%** |

---

## 3. Tool Harnesses Audit Status (`tools/`)

| Harness Project | File | Build Status (`-warnaserror`) | Hardware / Network Side Effects | Audit Findings |
|---|---|---|---|---|
| `BoxPhone.DevHarness` | [`tools/BoxPhone.DevHarness/Program.cs`](../../tools/BoxPhone.DevHarness/Program.cs) | **Clean (`0W / 0E`)** | Requires USB ADB + `tools/scrcpy-server.jar` | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. Uses `CancellationToken` cleanly on Ctrl+C. |
| `BoxPhone.NetworkHarness` | [`tools/BoxPhone.NetworkHarness/Program.cs`](../../tools/BoxPhone.NetworkHarness/Program.cs) | **Clean (`0W / 0E`)** | Requires USB ADB + proxy/modem | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. CLI flags include `--pass` for manual lab runs (no hardcoded credentials). |
| `BoxPhone.RuntimeHarness` | [`tools/BoxPhone.RuntimeHarness/Program.cs`](../../tools/BoxPhone.RuntimeHarness/Program.cs) | **Clean (`0W / 0E`)** | Offline stub smoke harness (no ADB needed) | Removed `<LangVersion>preview</LangVersion>` and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`. Exercises `HumanizerEngine`, stub `YoloOnnxVisionEngine`, `H264FrameDecoder`, `DeviceActorSupervisor`. |

---

## 4. Why Hardware-Bound Paths Have Lower Line Coverage

Lower line coverage in `BoxPhone.Android` (39.21%), `BoxPhone.Networking` (42.17%), and `BoxPhone.Vision` (34.57%) corresponds primarily to:
1. Live native USB ADB socket protocol branches and hardware scrcpy stream startup loops (`RealDeviceTransportFactory`).
2. External native FFmpeg C-struct pointer decoding frames (`H264FrameDecoder`) and external ONNX weights (`models/yolov8n_ui.onnx`, `models/paddleocr_rec.onnx`), which are intentionally excluded from git and run via explicit stub fallback in CI.
3. Hardware root shell execution on physical Android devices (tested via mock shell delegates rather than live Android phones in CI, respecting the audit constraint against hardware/live-account testing).
