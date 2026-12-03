# BoxPhone — Remote Android Control & Shopee OTP Login (`F00`) Incident Audit

- **Repository**: `https://github.com/johnherry123/BoxPhone` (`main`, baseline `16e48c7`)
- **Audit Scope**: Full 8 `src/` projects, `wwwroot/` web UI (`watch.html`, `control-center.js`, `h264-player.js`), `tests/BoxPhone.Tests`, and 3 `tools/` harnesses (`DevHarness`, `NetworkHarness`, `RuntimeHarness`).
- **Incident Statement**: Customers open BoxPhone's remote Android viewer (`watch.html` or studio panel) and attempt to sign in directly on the Shopee Android app using a phone number + SMS/app OTP; Shopee displays **`F00`** (with `F01` and related codes checked).
- **Important Evidence Rule**: This flow does **not** call private Shopee HTTP APIs from BoxPhone backend; all Shopee UI actions happen inside the Shopee Android app controlled remotely via scrcpy/ADB. Shopee's exact server-side trigger condition for `F00`/`F01` is external and proprietary; this report strictly separates **verified BoxPhone application bugs (fixed)** from **unverified hypotheses** and **external Shopee / Android environment constraints**.

---

## 1. Real Architecture & Remote Control Flow

### 1.1 Dependency Graph (Verified via `ArchitectureTests`)

```mermaid
flowchart TD
    UI["Web UI (watch.html, index.html, control-center.js, h264-player.js)"]
    Server["BoxPhone.Server (Endpoints, DeviceHub, TelemetryHub, VideoRelayService)"]
    App["BoxPhone.Application (Auth, Leases, AuditTracker, Network, OrderCapture, SessionReset)"]
    Runtime["BoxPhone.Runtime (DeviceActor, FSM, CircuitBreaker, WorkflowEngine, Humanizer)"]
    Android["BoxPhone.Android (AdbSmartSocketClient, ScrcpyControlSocket, TProxy/VPN Bootstrappers)"]
    Net["BoxPhone.Networking (HardKillSwitch, Socks5TunnelBridge, IpAuditorService)"]
    Vision["BoxPhone.Vision (H264FrameDecoder, YoloOnnxVisionEngine, PaddleOcrOnnxEngine)"]
    Infra["BoxPhone.Infrastructure (BoxPhoneDbContext, WAL Interceptor, DatabaseMaintenanceService)"]
    Shared["BoxPhone.Shared (ShopeeAuthModels, SecurityValidation, Contracts)"]

    UI --> Server
    Server --> App
    Server --> Infra
    App --> Runtime
    App --> Android
    App --> Net
    App --> Vision
    App --> Infra
    Runtime --> Shared
    Android --> Shared
    Net --> Shared
    Vision --> Shared
    Infra --> Shared
```

### 1.2 End-to-End Customer Remote Control -> Shopee OTP Login Sequence

```mermaid
sequenceDiagram
    actor C as Customer Browser (watch.html)
    participant S as ShareEndpoints & VideoRelayService
    participant L as Leases, Tunnel & AuditTracker
    participant D as ScrcpyControlRegistry / DeviceActor
    participant P as Android Phone (scrcpy + Shopee App)
    participant BG as Background Workers (ProxyCron / OrderCapture / Vision)

    C->>S: GET /s/{id} & /api/customer/{id}/manifest?k=...
    S->>L: Validate ShareLinkHash + AllowedSerialsCsv + AllowControl
    C->>S: WS /ws/customer/{id}/{serial} + H264Player
    S->>L: RegisterViewerConnection(id, serial) & BeginControlSession(ctlSessionId)
    S-->>C: Live H.264 NAL frames / no-store RAM JPEG fallback

    C->>S: Binary WS (OP_TOUCH_BEGIN/MOVE/END or OP_KEY_PRESS)
    S->>L: Check IsControlAllowed + CanControl(serial, "share:{id}") + Deduplicate Begin/End
    S->>D: InjectTouchAsync / InjectKeyAsync via UHID (id=1 touchscreen)
    D->>P: UHID event -> Physical touch/tap on Shopee app

    C->>S: POST /api/customer/{id}/action/{serial} (type="paste", text)
    S->>L: MarkDeviceCustomerActivity + CustomerActionGate (per-serial Semaphore)
    S->>D: SendTextSmartAsync -> UHID keyboard (ASCII) or Clipboard paste=true (Unicode)
    S->>L: RecordOperation (len only, zero raw text/OTP)

    Note over P,BG: Concurrently, Shopee requests OTP & runs background risk checks
    BG->>L: ProxyAutoRotationService checks IsAuthSessionActive OR IsDeviceInActiveCustomerControl
    BG->>L: OrderCaptureCoordinator checks IsAuthSessionActive OR IsDeviceInActiveCustomerControl before AutoReset
    alt Shopee renders F00 / F01 / CAPTCHA
        C->>S: POST /api/customer/{id}/report-issue/{serial} (code="F00")
        S->>D: ShopeeAuthSessionManager latches AutomationBlocked=true & trips CircuitBreaker
        BG->>D: VisionMonitoringService -> TryRecordVisionDetectionAsync -> Stops workflows cleanly
    end
```

---

## 2. Entry Points Audited Across Modules

| Area | Verified Entry Points | Key Findings |
|---|---|---|
| **Remote Device Control** | `watch.html`, `control-center.js`, `h264-player.js`, `/ws/stream/{serial}`, `/ws/customer/{id}/{serial}`, `DeviceHub`, `DeviceEndpoints`, `ShareEndpoints` | Fixed HTTP-vs-WS key ordering race, added per-device exclusive leases (`423 Locked`), deduplicated `TouchBegin`/`End`, added safety `TouchEnd` on abrupt WS disconnect, removed synthetic `KEYCODE_WAKEUP (224)` from `refresh-video`. |
| **Device Ownership & Multi-User Conflict** | `DeviceControlLeaseManager`, `DeviceEndpoints /control-lock`, `ShareEndpoints`, `DeviceHub`, `VideoRelayService` | Previously zero exclusivity between two admins or admin + guest share viewer. Now enforces `CanControl(serial, holderId)` consistently. |
| **User Authentication & OTP Gate** | `ShopeeAuthSessionManager`, `AuthSessionEndpoints`, `WorkflowToolEndpoints /run`, `DeviceHub`, `TelemetryBroadcastService`, `VisionMonitoringService` | Fixed workflow/SignalR bypasses when OTP/F00 lock is active; fixed Vision `TryRecordVisionDetectionAsync` ignoring `F00`/`F01`/`CAPTCHA` from `Idle` state. |
| **Input & Clipboard** | `ScrcpyControlSocket.SendTextSmartAsync`, `SetClipboardAsync`, `ReceiveDeviceMessagesLoopAsync`, `OrderCaptureCoordinator` | Pure ASCII uses HID keyboard (id=2); non-ASCII uses `SC_CONTROL_MSG_TYPE_SET_CLIPBOARD`; reverse clipboard logs only length (`{Len} chars`) and never persists non-OrderSN strings. Fixed `503` vs `400` status when scrcpy restarts. |
| **Background Workers & Resets** | `ProxyAutoRotationService`, `ReverseTunnelWatchdog`, `DeviceClockSyncService`, `OrderCaptureCoordinator`, `DeviceSessionResetOrchestrator` | Fixed `ProxyAutoRotationService` & `OrderCaptureCoordinator` so live controllable Customer Share sessions ALSO defer `AutoRotateMinutes` (`force-stop com.shopee.vn`) and `AutoResetAfterOrderCaptured`. |
| **Networking** | `PcUsbNetworkCoordinator`, `RealDeviceTransportFactory`, `RootTProxyBootstrapper`, `HardKillSwitch`, `IpAuditorService` | Fail-closed HardKillSwitch protects against real-IP leaks; blocks hosting/datacenter ASNs & duplicate fleet IPs; clamps TCP MSS=1340 and rejects QUIC/IPv6 to avoid UDP leaks. |
| **Screen Streaming & Vision** | `VideoNalBroadcaster`, `H264FrameDecoder`, `YoloOnnxVisionEngine`, `PaddleOcrOnnxEngine` | Added `Cache-Control: no-store` on frame JPEGs; fixed `H264FrameDecoder` `_cts` dispose race; calibrated `PaddleOcrOnnxEngine` Softmax confidence; exposed `IsStubMode`/`IsFfmpegAvailable` on `/health/ready`. |

---

## 3. Verification of `F00` Root Causes vs. Unverified Hypotheses

### 3.1 Confirmed BoxPhone Application Bugs That Could Trigger or Worsen OTP / `F00` Failures (Fixed)

| ID | File & Line | Actual Bug in BoxPhone | How It Affected Remote OTP Login | Status |
|---|---|---|---|---|
| `REM-001` | [`watch.html:806-836`](../../src/BoxPhone.Server/wwwroot/watch.html#L806-L836), [`control-center.js:1232`](../../src/BoxPhone.Server/wwwroot/js/control-center.js#L1232) | Typed characters (`0-9`) sent asynchronously over HTTP `/action` (`paste`) while `Backspace` / `Enter` / `Escape` jumped ahead over WebSocket `OP_KEY_PRESS`. | Typing digits + pressing `Backspace` or `Enter` executed out of order on Android, deleting wrong digits or submitting incomplete OTPs repeatedly -> triggers invalid/throttled OTP states. | **Fixed & Verified** |
| `REM-002` | [`ProxyAutoRotationService.cs:100-115`](../../src/BoxPhone.Application/Services/ProxyAutoRotationService.cs#L100-L115), [`OrderCaptureCoordinator.cs:264`](../../src/BoxPhone.Application/Orders/OrderCaptureCoordinator.cs#L264) | Cron auto-rotation only checked `ShopeeAuthSessionManager.IsAuthSessionActive`, which remained `Idle` if a customer logged in directly via `watch.html` without operator API call. `AutoResetAfterOrderCaptured` also lacked auth/share deferral. | `ProxyAutoRotationService` could run `am force-stop com.shopee.vn` and change exit proxy IP mid-OTP while a customer was active in `watch.html`. | **Fixed & Verified** |
| `REM-003` | [`ShareEndpoints.cs:390-395`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L390-L395), [`control-center.js:1040`](../../src/BoxPhone.Server/wwwroot/js/control-center.js#L1040) | Customer clicking `"Làm nét"` (`refresh-video`) called `WakeScreenAsync` -> injected synthetic `KEYCODE_WAKEUP (224)` (`KeyEvent(deviceId=-1, Injected)`), and Studio focus auto-called `wake` even during active OTP entry. | Unneeded synthetic `KeyEvent(deviceId=-1)` injected into foreground Shopee login/OTP screen contrary to `VideoRelayService.cs:100`. | **Fixed & Verified** |
| `REM-004` | [`VideoRelayService.cs:276-345`](../../src/BoxPhone.Server/Services/VideoRelayService.cs#L276-L345), [`watch.html:695-796`](../../src/BoxPhone.Server/wwwroot/watch.html#L695-L796) | Abrupt WebSocket disconnect or window blur mid-drag left Android UHID `TipSwitch` pressed down (`no TouchEnd`); duplicate `TouchBegin` packets were forwarded blindly; `wheel` timers could fire after offline/destroy. | Phantom touch-hold / erratic tap bursts during OTP keypad interaction on unstable mobile customer networks. | **Fixed & Verified** |
| `REM-005` | [`DeviceControlLeaseManager.cs`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs), [`ShareEndpoints.cs:470-478`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs#L470-L478) | Multiple users/viewers could click/type concurrently on the same phone; `ShareEndpoints` returned misleading `400 BadRequest` (`"Thao tác không hợp lệ."`) when scrcpy reconnected; no per-serial serialization on HTTP actions. | Input collisions and confusing client retry loops during critical OTP entry. | **Fixed & Verified** |
| `REM-006` | [`WorkflowToolEndpoints.cs:99-152`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs#L99-L152), [`DeviceHub.cs:74-108`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs#L74-L108), [`ShopeeAuthSessionManager.cs:702`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs#L702) | `/api/workflow-tools/run` and SignalR `DeviceHub` bypassed OTP/F00 automation locks; `TryRecordVisionDetectionAsync` dropped `F00`/`F01` detections whenever session was `Idle`. | Background automation or Vision missed tracking/halting when customers entered OTP manually from `Idle`. | **Fixed & Verified** |

### 3.2 Unverified Hypotheses & External Platform Limits (Not Proven Caused by BoxPhone Bugs)

Because **BoxPhone is neither Shopee's mobile binary nor Shopee's server**, **no source file or log in this repository can prove which internal Shopee anti-fraud signal triggers `F00` on any individual account**. The following remain **unverified hypotheses / external Shopee & Android environment limits**:

1. **Unverified Hypothesis — Rooted Android / TProxy / Sing-box Environment Telemetry**:
   Physical phones use `su`, bind-mounted `/proc/sys/kernel/random/boot_id`, `settings put global development_settings_enabled 0`, USB `adb` + `app_process` (`scrcpy-server`), and iptables REDIRECT (`RootTProxyBootstrapper`, `DeviceSessionResetOrchestrator`). Whether Shopee's native mobile SDK flags any of these signals on a given phone as `F00` is controlled solely by Shopee and is **unverified**.
2. **Unverified Hypothesis — `RotateSsaidAndGaid` Identity Reset Template**:
   [`DatabaseInitializer.cs:112`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseInitializer.cs#L112) seeds a template labeled `"Shopee VN — Gỡ & Cài mới lại APK (Chuẩn CH Play · Chống F00)"` with `RotateSsaidAndGaid = true` (`DeviceSessionResetOrchestrator.cs:544-564, 1088-1135`). Whether mutating `android_id`/`GAID`/`settings_ssaid.xml` reduces or *increases* `F00` / Play Integrity anomalies is **unverified**, and mutating hardware/OS identifiers conflicts with Shopee Terms of Service (`RISK-001` — should be disabled `RotateSsaidAndGaid = false` by default).
3. **Unverified Hypothesis — Upstream Proxy IP Reputation / SIM / Account Risk History**:
   Shopee evaluates account trust, SIM/phone history, residential/4G CGNAT IP reputation, velocity, and device-account binding server-side. Even with zero BoxPhone bugs and verified non-hosting ASN proxies, Shopee may return `F00` / `F01` independently (`PROVIDER_SECURITY_RESTRICTION`).
4. **Unverified Hypothesis — Hidden Text/Input Differences (`SendTextSmartAsync` UHID vs Clipboard)**:
   Typing OTP digits sequentially via BoxPhone web bar (`typeBar`) or pasting via clipboard behaves differently from tapping the on-screen Shopee keypad directly via scrcpy canvas taps (`OP_TOUCH_BEGIN/END`). Users experiencing `F00` on automated keyboard/clipboard fill may be seeing Shopee risk scoring outside BoxPhone's app defect boundary.

---

## 4. Error Code Investigation Table (`F00`, `F01`, `Fxx` & Related Errors)

All evidence below comes strictly from inspected repository source code (`ShopeeAuthModels.cs`, `YoloOnnxVisionEngine.cs`, `DeviceActor.cs`, `ShareEndpoints.cs`).

| Error Code | Thời điểm | Bước xảy ra | Nguồn lỗi | Bằng chứng | Nguyên nhân xác minh | Phương án xử lý |
|---|---|---|---|---|---|---|
| `F00` | Khi bấm đăng nhập / xác nhận OTP / thao tác trong app Shopee | Sau gửi yêu cầu hoặc hiển thị banner trên màn hình | `PROVIDER_SECURITY_RESTRICTION` *(Shopee decision)* | [`ShopeeAuthModels.cs:186-199`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L186-L199); [`YoloOnnxVisionEngine.cs:266`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs#L266) | **Không có tài liệu chính thức của Shopee xác nhận rule nội bộ (`UNVERIFIED_TRIGGER`)**. Tuy nhiên trong BoxPhone đã phát hiện & sửa các lỗi ứng dụng có thể làm trầm trọng thêm rủi ro (cắt phiên/xoay IP giữa OTP, lệch thứ tự phím `Backspace`/`Enter`, xung đột điều khiển, `KEYCODE_WAKEUP 224` ngoài ý muốn). | Dừng mọi workflow & cron xoay IP; giữ nguyên proxy IP (`PreservesProxyIp = true`); ghi nhận qua `Report Issue` hoặc Vision; chuyển khách/operator xác minh thủ công theo luồng chính thức của Shopee; tắt `RotateSsaidAndGaid` nếu vi phạm chính sách. |
| `F01` | Khi thao tác tài khoản / OTP trên Shopee | Sau đăng nhập / kiểm tra thiết bị / đặt hàng | `PROVIDER_SECURITY_RESTRICTION` | [`ShopeeAuthModels.cs:202-214`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L202-L214); [`YoloOnnxVisionEngine.cs:267`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs#L267) | Nguyên nhân máy chủ phía Shopee chưa xác minh (`PROVIDER_ERROR_F01_UNVERIFIED_TRIGGER`). | Dừng automation ngay, không spam retry OTP, giữ nguyên phiên mạng và chuyển kiểm tra thủ công. |
| `F02`, `D01`, `M01`, `M02` | Khi sử dụng Shopee (khuyến mãi/checkout/tài khoản) | Trong app Shopee | `PROVIDER_SECURITY_RESTRICTION` / `PROVIDER_ERROR` | [`ShopeeAuthModels.cs:217-245`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L217-L245); [`YoloOnnxVisionEngine.cs:268-270`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs#L268-L270) | Nhãn lỗi Shopee được cấu hình nhận diện trong YOLO (`ConfThreshold=0.55`). Nguyên nhân gốc từ Shopee chưa xác minh. | Halt workflow, mở Circuit Breaker (`DeviceActor`), báo cảnh báo lên Dashboard, không replay tự động. |
| `CAPTCHA` / `VERIFICATION_REQUIRED` | Trước hoặc sau nhập SĐT / OTP | Màn hình trượt/xoay/chọn hình Shopee | `PROVIDER_SECURITY_RESTRICTION` | [`ShopeeAuthModels.cs:247-264`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L247-L264); [`YoloOnnxVisionEngine.cs:271-274`](../../src/BoxPhone.Vision/YoloOnnxVisionEngine.cs#L271-L274) | Yêu cầu xác minh con người bổ sung từ Shopee. | Tuyệt đối không giải tự động/vượt CAPTCHA; khóa tự động hóa và chuyển người dùng thao tác trực tiếp bằng tay qua UI. |
| `OTP_EXPIRED` | Quá TTL mã OTP (mặc định 180s) | Bước chờ nhập / xác nhận OTP | `OTP_ERROR` | [`ShopeeAuthModels.cs:301-314`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L301-L314); [`ShopeeAuthSessionManager.cs:731-744`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs#L731-L744) | Mã OTP quá thời hạn sử dụng hoặc người dùng nhập chậm. | Chờ hết cooldown (60s) và chỉ bấm gửi lại khi có thao tác chủ động của người dùng (tối đa 3 lần/phiên). |
| `OTP_INVALID` | Nhập sai mã OTP hoặc gửi sai thứ tự ký tự | Bước nhập OTP | `OTP_ERROR` + có thể kèm `BOXPHONE_ERROR` (`REM-001`) | [`ShopeeAuthModels.cs:316-329`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L316-L329); `watch.html:806-836` | Sai mã do người dùng, hoặc do `Backspace`/`Enter` qua WS vượt mặt HTTP `paste` trước khi sửa `REM-001`. | Tuần tự hóa hàng đợi phím/text (`pasteChains`), giới hạn số lần thử (tối đa 5), hiển thị hướng dẫn kiểm tra kỹ mã mới nhất. |
| `HTTP_429` / `OTP_REQUEST_LIMIT_EXCEEDED` | Gửi OTP liên tiếp | Bước yêu cầu / gửi lại OTP | `PROVIDER_SECURITY_RESTRICTION` / `OTP_ERROR` | [`ShopeeAuthModels.cs:284-299`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L284-L299); [`ShopeeAuthSessionManager.cs:314-325`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs#L314-L325) | Vượt tần suất cho phép của Shopee hoặc giới hạn bảo vệ của BoxPhone (`3` lần / cooldown `60s`). | Chờ hết `Retry-After` / cooldown 5 phút, nghiêm cấm retry tự động. |
| `HTTP 503` (Control Restart) / `WS Closed` | Mất kết nối USB / `scrcpy-server` đang auto-heal / mạng yếu | Trong khi điều khiển từ xa trên `watch.html` | `CONNECTION_ERROR` / `DEVICE_ERROR` / `BOXPHONE_ERROR` (`REM-004`, `REM-005`) | [`ShareEndpoints.cs` (`/action`)](../../src/BoxPhone.Server/Api/ShareEndpoints.cs); [`DeviceTransportImpl.cs:218-280`](../../src/BoxPhone.Android/DeviceTransportImpl.cs#L218-L280); [`VideoRelayService.cs`](../../src/BoxPhone.Server/Services/VideoRelayService.cs) | Trước đây trả sai HTTP `400` khi `ScrcpyControlRegistry` trống hoặc kẹt chạm `TipSwitch` khi rớt WS. | Đã sửa trả `503 ServiceUnavailable` rõ ràng, tự phát `TouchPhase.End` khi đứt WS, và dọn drag/wheel ở frontend. |
| `HTTP_408_TIMEOUT` / `UNCLASSIFIED_ERROR` | Mất mạng proxy / timeout giữa lúc xác nhận | Sau khi bấm xác nhận OTP | `CONNECTION_ERROR` / `UNKNOWN_ERROR` | [`ShopeeAuthModels.cs:350-407`](../../src/BoxPhone.Shared/Models/ShopeeAuthModels.cs#L350-L407) | Không rõ Shopee đã xử lý yêu cầu trước đó hay chưa. | Tuyệt đối không tự gửi lại OTP/đăng nhập; giữ trạng thái & hướng dẫn quan sát màn hình điện thoại trước khi quyết định. |

---

## 5. Privacy & Structured Diagnostics Verification (§11)

- Implemented [`RemoteControlAuditTracker`](../../src/BoxPhone.Application/Services/RemoteControlAuditTracker.cs) + endpoints `GET/DELETE /api/devices/{serial}/diagnostics` in [`DeviceEndpoints.cs`](../../src/BoxPhone.Server/Api/DeviceEndpoints.cs):
  - Captures: `CorrelationId` (linked with `ShopeeAuthSessionManager`), `DeviceSerial`, `ControlSessionId` (`ws-...`, `share:{id}`, `op:{id}`), `LastOperationStartedUtc`, `LastOperationEndedUtc`, `ConnectionState`, `ActorState`, `ActiveWorkflowId`, `DuplicateEventCount`, `LeaseBlockedCount`, `ConnectionErrorCount`, `LastConnectionError`, `ReportedErrorCodes` (strict allowlist only: `F00`, `F01`, `F02`, `D01`, `M01`, `M02`, `CAPTCHA`, `OTP_TIMEOUT`, `OTP_FAILED`, etc.), `BoxPhoneVersion`, `AndroidVersion`, and `RelatedAppVersion` (`com.shopee.vn`).
  - Zero-secret guarantee: Tested end-to-end by `LoggerPipeline_NeverLogsRawOtpText_OrShareSecretKey` asserting that neither OTP/pasted text (`"994411"`), phone hint (`"0987654321"`), nor share secret appears in logs or diagnostic API output. Logs rotate cleanly with `50 MB` max size & `30` retained files (`Program.cs`). Frame JPEGs carry `Cache-Control: no-store`.

---

## 6. Supported Authentication Practices (Compliance Recommendations)

When Shopee rejects a remote/proxied environment with `F00`/`F01` or additional verification checks:
1. **Supported Flow First**: Recommend customers authenticate directly on a **clean, unrooted physical device running unmodified official Android and official Google Play Shopee app** on their genuine mobile/ISP connection whenever Shopee policies reject proxied or rooted remote environments.
2. **Respect External Limits as External**: Treat `F00`/`F01`/CAPTCHA/429 strictly as **stop signals** (`BlocksAutomation = true`), never attempt device spoofing (`RotateSsaidAndGaid = false` default recommended), never bypass CAPTCHA, and never auto-retry OTP requests.
3. **Human-Only Assisted Control**: If remote viewing/assistance is authorized by the account owner on supported test devices, use sequential single-owner control (`DeviceControlLeaseManager`), zero background workflows, pinned network settings (no auto-rotation), and explicit customer visual confirmation on official Shopee UI.

---

## 7. Files Modified Across Full Audit & Incident Pass

- Build/CI/Ops: [`Directory.Build.props`](../../Directory.Build.props), all 8 `src/*/*.csproj`, 3 `tools/*/*.csproj`, [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml), [`Start-BoxPhone.bat`](../../Start-BoxPhone.bat), [`Start-BoxPhone-Production.bat`](../../Start-BoxPhone-Production.bat), [`tools/README.md`](../../tools/README.md).
- Backend/Domain: [`SecurityValidation.cs`](../../src/BoxPhone.Shared/Security/SecurityValidation.cs), [`DatabaseMaintenanceService.cs`](../../src/BoxPhone.Infrastructure/Persistence/DatabaseMaintenanceService.cs), [`PersistenceServiceExtensions.cs`](../../src/BoxPhone.Infrastructure/PersistenceServiceExtensions.cs), [`H264FrameDecoder.cs`](../../src/BoxPhone.Vision/H264FrameDecoder.cs), [`PaddleOcrOnnxEngine.cs`](../../src/BoxPhone.Vision/PaddleOcrOnnxEngine.cs), [`DeviceControlLeaseManager.cs`](../../src/BoxPhone.Application/Services/DeviceControlLeaseManager.cs), [`RemoteControlAuditTracker.cs`](../../src/BoxPhone.Application/Services/RemoteControlAuditTracker.cs), [`ShopeeAuthSessionManager.cs`](../../src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs), [`PublicShareTunnelService.cs`](../../src/BoxPhone.Application/Services/PublicShareTunnelService.cs), [`ProxyAutoRotationService.cs`](../../src/BoxPhone.Application/Services/ProxyAutoRotationService.cs), [`OrderCaptureCoordinator.cs`](../../src/BoxPhone.Application/Orders/OrderCaptureCoordinator.cs), [`OrderExportAndT3Service.cs`](../../src/BoxPhone.Application/Orders/OrderExportAndT3Service.cs), [`RealDeviceTransportFactory.cs`](../../src/BoxPhone.Application/Services/RealDeviceTransportFactory.cs).
- Server/Frontend: [`Program.cs`](../../src/BoxPhone.Server/Program.cs), [`AuthServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/AuthServiceExtensions.cs), [`CoreServiceExtensions.cs`](../../src/BoxPhone.Server/Hosting/CoreServiceExtensions.cs), [`EndpointExtensions.cs`](../../src/BoxPhone.Server/Hosting/EndpointExtensions.cs), [`DeviceEndpoints.cs`](../../src/BoxPhone.Server/Api/DeviceEndpoints.cs), [`ShareEndpoints.cs`](../../src/BoxPhone.Server/Api/ShareEndpoints.cs), [`WorkflowToolEndpoints.cs`](../../src/BoxPhone.Server/Api/WorkflowToolEndpoints.cs), [`OrderEndpoints.cs`](../../src/BoxPhone.Server/Api/OrderEndpoints.cs), [`AdminDatabaseEndpoints.cs`](../../src/BoxPhone.Server/Api/AdminDatabaseEndpoints.cs), [`DeviceHub.cs`](../../src/BoxPhone.Server/Hubs/DeviceHub.cs), [`VideoRelayService.cs`](../../src/BoxPhone.Server/Services/VideoRelayService.cs), [`watch.html`](../../src/BoxPhone.Server/wwwroot/watch.html), [`control-center.js`](../../src/BoxPhone.Server/wwwroot/js/control-center.js).
- Tests: [`FullAuditRemediationTests.cs`](../../tests/BoxPhone.Tests/Audit/FullAuditRemediationTests.cs), [`RemoteControlIncidentTests.cs`](../../tests/BoxPhone.Tests/Audit/RemoteControlIncidentTests.cs), [`Batch4AndroidTests.cs`](../../tests/BoxPhone.Tests/Transport/Batch4AndroidTests.cs), [`SessionStateMachineTests.cs`](../../tests/BoxPhone.Tests/Phase7/SessionStateMachineTests.cs), [`ActorTests.cs`](../../tests/BoxPhone.Tests/Runtime/ActorTests.cs).

---

## 8. Test Results Before & After

| Metric | Baseline (`16e48c7`) | Final Verified (`task-1045`) |
|---|---|---|
| Vulnerable NuGet packages (`dotnet list --vulnerable --include-transitive`) | 3 (suppressed via `NoWarn`) | **0 across all 12 projects** |
| Release build (`-warnaserror`) | Not checked with `-warnaserror` | **0 Warning(s), 0 Error(s)** (`6.62s`) |
| Full test suite (`dotnet test tests/BoxPhone.Tests -c Release`) | `463 Passed, 0 Failed, 0 Skipped` | **`479 Passed, 0 Failed, 0 Skipped` (verified in 2 consecutive runs: 21s + 19s)** |
| Overall Line / Branch Coverage | `55.34%` / `42.35%` | **`58.75%` line / `45.00%` branch** (`BoxPhone.Server`: `58.52% -> 65.52%`, `BoxPhone.Vision`: `25.64% -> 36.90%`) |

---

## 9. Remaining Risks & Production Conditions

- See [`REMAINING-RISKS.md`](REMAINING-RISKS.md) (`RISK-001`..`RISK-007`) and [`PRODUCTION-READINESS.md`](PRODUCTION-READINESS.md).
- Summary of unresolved external conditions before Production rollout:
  1. Supply non-placeholder production secrets (`Jwt__Key`, `Auth__ApiKey`, `T3Integration__WebhookSecret`) and run via `Start-BoxPhone-Production.bat`.
  2. Policy sign-off to default `RotateSsaidAndGaid = false` where strict Shopee ToS compliance is required (`RISK-001`).
  3. Install checksum-verified `tools/scrcpy-server.jar` and external FFmpeg `7.1.x` DLLs / ONNX models if background Vision `F00` detection is relied upon (`GET /health/ready` surfaces stub status).
  4. Physical USB phone + live Shopee account verification was intentionally withheld under audit policy constraints and requires authorized operator acceptance on staging devices.

---

## 10. Round 2 Re-Verification Addendum (`4c54049` -> Round 2 Remediation)

- **Scope Verified:** Re-audited `ShopeeAuthSessionManager`, `AuthSessionEndpoints`, `DeviceEndpoints`, `ShareEndpoints`, `DeviceSessionResetOrchestrator`, `VisionDependencyProbe`, and `TelemetryBroadcastService`.
- **Policy & Identity Spoofing Fix (`BP-015` / resolving prior `RISK-001`):** `RotateSsaidAndGaid` now defaults to `false` everywhere, `POST/PUT /api/session-reset/templates` rejects enabling `RotateSsaidAndGaid = true` (`400 BadRequest`), `DeviceSessionResetOrchestrator` fails closed if a persisted template attempts identity rotation, and allowed reset purposes are strictly scoped to `Maintenance`, `PrivacyWipe`, and `AuthorizedHandover` with mandatory destructive confirmations.
- **Per-Device Auth Session Isolation (`BP-013`):** Scoped operators are restricted server-side on `/api/devices/{serial}/auth-session*`, `/api/devices/auth-sessions`, `/ws/stream/{serial}`, `DeviceHub`, and `TelemetryHub` broadcasts (`403 Forbidden` out of scope); customer share links and T3 portal tokens cannot invoke auth-session APIs or escalate privileges.
- **Readiness & Stub Transparency (`BP-018` / `BP-021`):** Fixed `YoloOnnxVisionEngine.IsStubMode` and `PaddleOcrOnnxEngine.IsStubMode` so missing/uninitialized ONNX weights always surface `DEGRADED` in `/health/ready` and `/api/system/dependencies` rather than reporting `yoloStubMode = false` before initialization.
- **Honest External Boundary:** Full Round 2 verification (`490/490` tests passed, `20/20` architecture tests passed; see [`ROUND-2-AUDIT.md`](ROUND-2-AUDIT.md)) confirms BoxPhone application controls only. Physical USB Android tests (`0` phones attached) and live Shopee authentication endpoints were not executed; external Shopee `F00`/`F01` risk decisions remain outside application guarantees.
