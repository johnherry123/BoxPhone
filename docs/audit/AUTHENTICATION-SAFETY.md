# Shopee Authentication Safety, OTP Reliability & Platform Policy Audit

This report audits Shopee user login / OTP workflows from an end-to-end reliability, safety, and platform-compliance perspective. It strictly separates **fixable application defects** from **Shopee server-side risk decisions**, and evaluates platform policy compliance candidly without fabricating unverified causes for `F00` or `F01`.

Detailed state-transition diagrams and earlier deep-dive notes remain archived under [`docs/audit/shopee-authentication/`](shopee-authentication/00-EXECUTIVE-SUMMARY.md).

---

## 1. How BoxPhone Observes Login, OTP, F00/F01 & Risk States

BoxPhone does **not** directly call private Shopee login HTTP endpoints; the operator or customer performs login directly on the physical Android phone via scrcpy/manual screen interaction. BoxPhone tracks login state via two cooperative mechanisms:

1. **Explicit Operator/API Auth State Machine** ([`ShopeeAuthSessionManager`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs) & [`AuthSessionEndpoints`](../../src/BoxPhone.Server/Api/AuthSessionEndpoints.cs)):
   - States (`ShopeeAuthSessionState` in [`ShopeeAuthModels.cs:10-25`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L10-L25)):
     `Idle`, `AuthenticationPending`, `OtpRequesting`, `OtpSent`, `OtpVerifying`, `VerificationRequired`, `Authenticated`, `OtpExpired`, `SessionExpired`, `RateLimited`, `AccountRestricted`, `Failed`, `Cancelled`.
   - Operator/UI transitions record: OTP sent + TTL (`DefaultOtpTtlSeconds = 180`), resend cooldown (`DefaultResendCooldownSeconds = 60`, `DefaultMaxOtpRequests = 3`), verify attempt cap (`DefaultMaxVerifyAttempts = 5`), invalid/expired OTP outcomes (`OTP_INVALID`, `OTP_EXPIRED`), CAPTCHA/additional verification (`VERIFICATION_REQUIRED`), rate limiting (`HTTP_429`), restriction (`ACCOUNT_RESTRICTED`), network timeout (`NETWORK_TIMEOUT_OUTCOME_UNKNOWN`), or raw codes `F00`, `F01`, `F02`, `D01`, `M01`, `M02`.
   - **Never stores** raw OTP digits, passwords, cookies, or Shopee session tokens (stores only masked account hint + correlation ID).

2. **Vision AI Screen Observation** ([`YoloOnnxVisionEngine`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs#L57-L63,L259-L281), [`DeviceActor.cs:701-715`](../../src/BoxPhone.Runtime/Actors/DeviceActor.cs), [`VisionMonitoringService.cs`](../../src/BoxPhone.Application/Services/VisionMonitoringService.cs)):
   - Trained YOLO class labels (`ConfThreshold = 0.45f`, `SelectErrorCode` cutoff `0.55f`):
     `shopee_error_f00` -> `AppErrorCode.F00`
     `shopee_error_f01` -> `AppErrorCode.F01`
     `shopee_error_d01` -> `AppErrorCode.D01`
     `shopee_error_m01` -> `AppErrorCode.M01`
     `shopee_error_m02` -> `AppErrorCode.M02`
     `captcha_slider` / `captcha_puzzle` / `captcha_rotate` -> `AppErrorCode.Unknown` (mapped to `"CAPTCHA"` in `VisionMonitoringService.cs:86`!).
   - Also notes dependency: if `models/yolov8n_ui.onnx` or FFmpeg `7.1.x` DLLs are absent (`H264FrameDecoder.IsFfmpegAvailable == false` or `yolo.IsStubMode == true`), `VisionMonitoringService` explicitly logs standby and performs no synthetic detection — operators must observe via live screen stream or record outcome manually.

---

## 2. Factual Handling of `F00`, `F01`, and Other Provider Decisions (Zero Guessing)

[`ShopeeErrorClassifier`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L180-L407) strictly classifies `F00`, `F01`, `F02`, `D01`, `M01`, `M02`, `HTTP 429`, `403`, and CAPTCHA as `ShopeeErrorSource.ProviderDecision` with:
- `IsRetryable = false`
- `RequiresManualIntervention = true`
- `BlocksAutomation = true`
- `PreservesProxyIp = true`
- Explicit `UNVERIFIED_TRIGGER` classification notes (`"nguyên nhân nội bộ phía Shopee: UNVERIFIED"`) rather than claiming unverified internal Shopee server rules.

When any of these signals arrives (either from `POST /api/devices/{serial}/auth-session/outcome` or Vision `TryRecordVisionDetectionAsync`):
1. `AutomationBlocked = true` is latched on the device session.
2. `ProxyPinLease` preserves the current proxy IP (preventing sudden mid-session IP flips that exacerbate verification failures).
3. Automated workflows and IP rotations are refused until an operator inspects the physical device screen, resolves the prompt manually via official Shopee UI, and clears/resets the circuit breaker + auth state.

> [!IMPORTANT]
> BoxPhone cannot guarantee Shopee will never return `F00`, `F01`, `HTTP 429`, or account restrictions — those are external server-side security decisions made by Shopee. BoxPhone's responsibility is ensuring the **host software never causes self-inflicted auth failures** (mid-OTP IP swaps, duplicate concurrent verification taps, unbounded retries, background workflow interference, or concurrent multi-user screen inputs).

---

## 3. Application Bugs Found & Fixed in This Audit

| ID | Severity | File & Line | Bug / Bypass Found | Fix Implemented & Verified |
|---|---|---|---|---|
| `AUTH-001` | **P0** | [`WorkflowToolEndpoints.cs:99-152`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs#L99-L152) | `POST /api/workflow-tools/run` dispatched workflows to devices WITHOUT checking `ShopeeAuthSessionManager.IsAutomationBlocked(serial)`, bypassing the `DeviceEndpoints` OTP/F00 guard! | Injected `ShopeeAuthSessionManager` & `DeviceControlLeaseManager` into `/run`, skipped and reported `blockedByAuthOrLock`, and returned `409 Conflict` when target devices are blocked. Verified by `WorkflowToolRun_And_DeviceHub_BlockExecution_WhenAuthSessionBlockedOrSerialInvalid`. |
| `AUTH-002` | **P0** | [`DeviceHub.cs:74-108`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs#L74-L108) | SignalR `DeviceHub.StartWorkflow` and `DeviceHub.TriggerIpRotation` bypassed both `IsAutomationBlocked` and `IsAuthSessionActive`, allowing WebSocket UI calls to kill/rotate `com.shopee.vn` mid-OTP. | Injected optional `ShopeeAuthSessionManager` and `DeviceControlLeaseManager`, validated device serials, and threw `HubException` if automation is blocked or an OTP session is active. Verified in `FullAuditRemediationTests`. |
| `AUTH-003` | **P0** | [`DeviceControlLeaseManager.cs`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs) + [`ShareEndpoints.cs:397-408`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L397-L408) + [`VideoRelayService.cs`](../../src/BoxPhone.Server/Services/VideoRelayService.cs#L329-L333) | Two operators (or an operator assisting OTP entry + a writable Customer Share viewer) could send overlapping touches/keys/paste text into the OTP screen simultaneously. | Added per-device exclusive `DeviceControlLeaseManager` enforced across REST (`423 Locked`), Customer Share actions (`423 Locked`), SignalR `DeviceHub`, and WebSocket binary control packets. Verified in `ControlLock_Api_BlocksConcurrentOperatorAndCustomerShare_UntilReleased`. |
| `AUTH-004` | **P1** | [`PaddleOcrOnnxEngine.cs:157-202`](../../src/BoxPhone.Vision/PaddleOcrOnnxEngine.cs#L157-L202) | `DecodeCtcGreedy` averaged unnormalized logits as `MeanConfidence` instead of softmax probabilities and had no low-confidence token threshold, risking noisy error-code reads. | Added numerically stable row-wise Softmax normalization and `MinTokenConfidence = 0.35f` token filtering. Verified by `PaddleOcrOnnxEngine_DecodeCtcGreedy_UsesCalibratedSoftmaxConfidence_AndDropsNoise`. |

---

## 4. Platform Compliance Evaluation (Components With ToS / Policy Risk)

The audit reviewed all device manipulation and automation components against Shopee Terms of Service and safe engineering standards:

| Component | File & Line | Behavior Observed | Policy Risk Assessment | Recommended Action |
|---|---|---|---|---|
| **Root Identity Spoofing (`RotateSsaidAndGaid`)** | [`DeviceSessionResetOrchestrator.cs:544-564, 1088-1135`](../../src/BoxPhone.Application/SessionReset/DeviceSessionResetOrchestrator.cs#L544-L564); [`DatabaseInitializer.cs:112`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseInitializer.cs#L112) | Uses root (`su -c`) to mutate `android_id`, `advertising_id`, `/proc/sys/kernel/random/boot_id` (bind mount), and `/data/system/users/0/settings_ssaid.xml`, and labels the seeded template *"Chuẩn CH Play · Chống F00"*. | **HIGH RISK**: Manipulating hardware/OS device identity identifiers to reset identity/evade platform detection conflicts with Shopee anti-abuse & ToS policies, triggers unverified integrity failures, and makes unsubstantiated `"Chống F00"` causal claims. | **Disable by default**: Set `RotateSsaidAndGaid = false` in seeded templates, remove unverified `"Chống F00"` naming claims, and use standard supported troubleshooting (`pm clear` / clean Play Store reinstall / clean network diagnostics) instead of identity mutation. *(Requires explicit operator approval before breaking existing operator reset workflows, documented in `REMAINING-RISKS.md`.)* |
| **Root Zero-TUN TProxy Stealth / Event Origin Masking** | [`RootTProxyBootstrapper.cs`](../../src/BoxPhone.Android/Bootstrapping/RootTProxyBootstrapper.cs#L233); [`ScrcpyControlSocket.cs:16,52,182`](../../src/BoxPhone.Android/Scrcpy/ScrcpyControlSocket.cs#L182); [`StealthWorkflowDeviceOps.cs`](../../src/BoxPhone.Runtime/Workflow/StealthWorkflowDeviceOps.cs) | Designed specifically to avoid `VPN` flags (`tun0`), avoid Accessibility service flags (`ProductionStealth = true`), and emit hardware UHID input without `FLAG_IS_GENERATED_EVENT`. | **MODERATE–HIGH RISK** if used to run automated multi-account checkout/farming bots against live Shopee accounts. Safe/benign when used purely for authorized manual QA/remote device farm administration. | Keep `ShopeeAuthSessionManager` automation locks active; **prohibit running automated scripts during login/OTP/CAPTCHA**; require manual user interaction on official Shopee UI whenever risk checks appear. |
| **OTP / Verification Safety Gate** | [`ShopeeAuthSessionManager.cs`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs) | Halts automation on OTP/CAPTCHA/`F00`/`F01`/`429`, caps OTP requests (3), cooldowns (60s), verify attempts (5), pins proxy IP instead of jumping IPs. | **COMPLIANT & PROTECTIVE**: Prevents bot-like retry storms and abrupt IP switching during user verification. | Retain as mandatory pre-workflow gate across all entrypoints (now enforced in `WorkflowToolEndpoints` and `DeviceHub` as well as `DeviceEndpoints`). |
