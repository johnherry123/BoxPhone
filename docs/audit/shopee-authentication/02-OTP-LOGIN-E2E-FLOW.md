# End-to-End OTP Login Lifecycle Audit (Phase 2)

## 1. Sơ đồ luồng trạng thái chuẩn hóa (`ShopeeAuthSessionManager`)

```text
Idle
 ├── StartSessionAsync(accountHint, market) ──► AuthenticationPending (Pin Proxy = ON, AutomationBlocked = true)
 │      ├── BeginOtpRequestAsync() ──────────► OtpRequesting (Guard trùng request + Cooldown 60s + Max 3 lần)
 │      │      ├── MarkOtpSentAsync() ───────► OtpSent (TTL = 180s, ResendAvailable = +60s)
 │      │      │      ├── BeginOtpVerificationAsync() ──► OtpVerifying (VerifyAttempt <= 5, kiểm tra TTL)
 │      │      │      │      ├── CompleteAuthenticationAsync() ──► Authenticated (Mở PostLoginGate, bỏ Pin)
 │      │      │      │      └── RecordProviderOutcomeAsync(...) ──► Failed / OtpSent / VerificationRequired / RateLimited / AccountRestricted
 │      │      │      └── Expired (now >= OtpExpiresUtc) ──► OtpExpired
 │      │      └── RecordProviderOutcomeAsync(Timeout/429/F00) ──► Failed / RateLimited
 └── Cancel / Reset / 6-Step Session Reset ──► Cancelled / Idle (Release Pin Proxy)
```

---

## 2. Kết quả kiểm tra chi tiết từng giai đoạn

### 2.1. Khởi tạo đăng nhập (`StartSessionAsync`)
- **Validation đầu vào** ([ShopeeAuthModels.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Shared/Models/ShopeeAuthModels.cs)):
  - Chuẩn hóa và kiểm tra `Market` thuộc tập `{VN, SG, MY, TH, ID, PH, TW, BR}` (mặc định `VN`).
  - Kiểm tra số điện thoại VN (`0[3/5/7/8/9]xxxxxxxx` hoặc `+84...`) hoặc username/email hợp lệ, chặn ký tự điều khiển và dài > 64 ký tự.
  - Tự động **mask** định danh (`0987654321` -> `098****321`) trước khi lưu snapshot hoặc ghi log.
- **Chống duplicate submission & race**:
  - Backend giữ `SemaphoreSlim(1,1)` theo `serial` và từ chối `409 AUTH_SESSION_ALREADY_IN_PROGRESS` nếu phiên đang active (`AuthenticationPending`, `OtpRequesting`, `OtpSent`, `OtpVerifying`, `VerificationRequired`).
  - Frontend bọc `withActionLock` cho `#login-form`, nút xoay IP, nút reset phiên, biểu mẫu bind tài khoản để chặn double click.
  - Từ chối khởi tạo phiên mới nếu thiết bị đã đăng ký `HardKillSwitch` đang `Active` (`409 KILL_SWITCH_ACTIVE`) hoặc `DeviceActor.IsCircuitBreakerOpen` đang mở (`409 CIRCUIT_BREAKER_OPEN`).

### 2.2. Gửi và nhận OTP (`BeginOtpRequestAsync` → `MarkOtpSentAsync`)
- **Giới hạn & cooldown**:
  - Tối đa `DefaultMaxOtpRequests = 3` lần trong 1 phiên; vượt ngưỡng trả `429 OTP_REQUEST_LIMIT_EXCEEDED`.
  - Cooldown gửi lại tối thiểu 60s mặc định (`DefaultResendCooldownSeconds = 60`, phạm vi cấu hình 15..300s); vi phạm trả `429 OTP_RESEND_COOLDOWN`.
- **Chống gửi trùng & mất đồng bộ**:
  - Khi đang ở trạng thái `OtpRequesting`, request gửi OTP thứ 2 bị chặn ngay với `409 DUPLICATE_OTP_REQUEST`.
  - **Không có retry tự động** ở bất kỳ tầng nào đối với thao tác gửi OTP.
- **Giữ nguyên IP & ngăn force-stop app giữa chừng**:
  - Từ khi `AuthenticationPending`, `ShopeeAuthSessionManager` giữ proxy pin lease (`PinForCriticalWorkflow`) và `ProxyAutoRotationService.TickRotationCronAsync` bỏ qua xoay IP / probe ngầm trên serial đó. Các API `/rotate-ip`, `/network-mode rotate-now`, `/broadcast/rotate-ip` đều chặn hoặc bỏ qua thiết bị đang trong phiên OTP.

### 2.3. Xác minh OTP (`BeginOtpVerificationAsync` → `CompleteAuthenticationAsync`)
- **Kiểm tra định dạng & hết hạn**:
  - Kiểm tra độ dài OTP nằm trong khoảng 4..8 chữ số (`INVALID_OTP_LENGTH`) nhưng **tuyệt đối không nhận/lưu/log giá trị mã OTP**.
  - Trước khi gửi xác minh, nếu `now >= OtpExpiresUtc` (mặc định 180s), hệ thống chuyển thẳng sang `OtpExpired` và trả `409 OTP_EXPIRED` (không để lọt xác minh mã cũ).
  - Giới hạn `DefaultMaxVerifyAttempts = 5` lần thử cho mỗi OTP vừa cấp.
- **Nguyên tắc không giả định thành công & xử lý timeout**:
  - `BeginOtpVerificationAsync` chỉ chuyển tới `OtpVerifying`, **chưa đánh dấu `Authenticated`**. Chỉ sau khi nhận xác nhận hợp lệ mới cho phép gọi `CompleteAuthenticationAsync`.
  - Nếu gặp `HTTP 408` / network timeout, `ShopeeAuthErrorClassifier` gắn `Classification = NETWORK_TIMEOUT_OUTCOME_UNKNOWN`, `IsRetryable = false`, `BlocksAutomation = true`, hướng dẫn operator kiểm tra màn hình trước khi thao tác tiếp (tuyệt đối không auto-resubmit).
- **Bảo vệ tuần tự khi nhập phím qua scrcpy**:
  - `ScrcpyControlSocket.SendTextSmartAsync` dùng `_textSequenceLock` và UI dùng `PASTE_QUEUES` + `KEY_QUEUES` để ký tự OTP không bao giờ bị chèn lẫn.

### 2.4. Sau khi xác thực thành công (`Authenticated` & Post-Login Gate)
- **Tính đồng nhất Frontend ↔ Backend ↔ Worker**:
  - Khi chuyển sang `Authenticated`, `AutomationBlocked = false`, release proxy pin lease và phát event SignalR `OnAuthSessionUpdated`.
  - Bất kỳ tác vụ tự động nào khởi chạy qua `POST /api/devices/{serial}/workflow/start` đều kiểm tra `authSessions.IsAutomationBlocked(serial)` và trả `409 Conflict` nếu phiên OTP chưa hoàn tất hoặc đang kẹt ở lỗi `F00`/`F01`/`CAPTCHA`.
  - Cung cấp endpoint và hàm `CheckPostLoginReady(serial)` kiểm tra đồng thời: `State == Authenticated`, không bị `AutomationBlocked`, `HardKillSwitch` không khóa (`Released`), và `DeviceActor.IsCircuitBreakerOpen == false`.
