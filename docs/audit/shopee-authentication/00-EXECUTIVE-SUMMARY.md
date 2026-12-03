# Executive Summary — Shopee Authentication, Security & Reliability Audit (`BoxPhone`)

- **Audit Scope**: Toàn bộ repository `d:\APPLICATION CODE\BoxPhone` (8 source projects + 3 harness tools + 1 xUnit test suite + WebUI `wwwroot/` + scripts trong `tools/`).
- **Ngày thực hiện**: `2026-12-03` (`main` commit `4c1437c` trước khi chỉnh sửa).
- **Trạng thái kiểm chứng cuối cùng**:
  - `dotnet build BoxPhone.slnx -c Release --no-restore`: **Build succeeded, 0 Warning(s), 0 Error(s)**.
  - `dotnet test tests/BoxPhone.Tests --verbosity normal`: **463/463 passed (425 baseline + 38 test case mới/bổ sung, 0 failed, 0 skipped)**.
  - Không thực hiện bất kỳ kiểm thử tự động hay hàng loạt nào trên tài khoản Shopee thật.

---

## 1. Kết luận kiến trúc cốt lõi (Important Reality Check)

**`BoxPhone` KHÔNG gọi API đăng nhập / gửi OTP trực tiếp của Shopee (không dùng Shopee Open Platform OAuth hay API riêng để login).**

Hệ thống là **nền tảng điều khiển farm thiết bị Android vật lý qua ADB + scrcpy** kết hợp proxy cách ly theo từng máy:
1. Người vận hành (hoặc Workflow DSL / khách được chia sẻ màn hình) tương tác trực tiếp với màn hình ứng dụng Android `com.shopee.vn` được stream H.264 qua WebSocket (`VideoRelayService`) và điều khiển qua `ScrcpyControlSocket`.
2. Cơ sở dữ liệu `ShopeeAccountEntity` chỉ lưu username gắn với thiết bị (`Id`, `AssignedDeviceSerial`, `Username`, `UpdatedUtc`) — **không lưu mật khẩu Shopee, OTP, cookie phiên hay access token Shopee**.
3. Nguồn giao tiếp HTTPS duy nhất liên quan tới Shopee ngoài thiết bị Android là `SpxExpressTrackingAdapter` truy vấn trạng thái vận đơn công khai của SPX Express (`spx.vn`).

> [!IMPORTANT]
> **Ranh giới trách nhiệm đối với lỗi `F00` / `F01` / hạn chế tài khoản:**
> Các mã `F00`, `F01` (và `F02`) là **mã quyết định rủi ro / chặn bảo mật phía máy chủ Shopee**. Shopee không công bố đặc tả nội bộ về điều kiện kích hoạt chính xác cho `F00`/`F01`. Do đó:
> - Chúng ta **không gán nguyên nhân nội bộ giả định** (`UNVERIFIED` đối với rule phía Shopee) và **không cam kết Shopee sẽ không bao giờ trả `F00`/`F01`**.
> - Audit này tập trung loại bỏ **100% các nguyên nhân gốc phát sinh từ ứng dụng `BoxPhone`** (ngắt phiên giữa lúc nhập OTP do cron xoay IP/force-stop app, chèn ký tự khi paste/nhập song song qua scrcpy, bão retry/timeout mạng, lỗ hổng mất kết nối Vision/CircuitBreaker, lỗ hổng SSRF/lộ mật khẩu proxy, double-submit ở UI) làm xấu độ tin cậy phiên OTP hoặc khiến tài khoản bị Shopee đánh giá bất thường.

---

## 2. Tổng hợp các phát hiện nghiêm trọng & Mức độ rủi ro

| ID | Mức độ | Phân loại | Hiện trạng trước Audit | Đã sửa & Kiểm chứng |
|---|---|---|---|---|
| **RC-01** | **Critical** | Vision & CircuitBreaker | `IVisionEngine`/`YoloOnnxVisionEngine` không được đăng ký DI; `DeviceActor` không tiêu thụ frame; `Idle`/`Ready` từ chối `CaptchaDetected`; `TelemetryBroadcastService` bỏ qua `ErrorCodeFound` & `CircuitBreakerTripped` | Đã nối `IVisionEngine` + `VisionMonitoringService` + `DeviceActor.EvaluateFrameWithVisionAsync` + mở `Idle`/`Ready -> CaptchaDetected` + broadcast `ErrorCodeFound`/`CircuitBreakerTripped` |
| **RC-02** | **Critical** | OTP Stability / Cron | `ProxyAutoRotationService` chạy định kỳ 20s chỉ kiểm tra `upstream.IsPinned` của `WorkflowEngine`, nên khi người dùng đang nhập OTP thủ công có thể bị cron gọi `am force-stop com.shopee.vn` + đổi IP giữa chừng; KillSwitch self-heal không có backoff gây spam probe | Đã tích hợp `ShopeeAuthSessionManager` giữ pin proxy trong suốt phiên OTP/CAPTCHA; thêm backoff lũy thừa (`20s..300s`) cho self-heal KillSwitch |
| **RC-03** | **High** | Scrcpy Concurrency | `ScrcpyControlSocket.SendTextSmartAsync` chỉ lock từng gói gửi (`_writeLock`), khiến 2 request `/paste` hoặc gõ đồng thời bị chèn lẫn ký tự OTP/mật khẩu | Đã thêm `_textSequenceLock` (`SemaphoreSlim(1,1)`) bọc toàn bộ chuỗi phím trong `SendTextSmartAsync` + `KEY_QUEUES` ở JS |
| **RC-04** | **High** | Auth Session Lifecycle | Chưa có state machine cho phiên OTP, chưa có `CorrelationId`, chưa giới hạn gửi trùng OTP, kiểm tra hết hạn OTP hoặc post-login gate | Đã xây dựng `ShopeeAuthSessionManager` (13 trạng thái, cooldown 60s, max 3 OTP / 5 verify, TTL, post-login gate) + API `/api/devices/{serial}/auth-session/*` |
| **RC-05** | **Critical** | Secrets / SSRF / Locks | `ProxyEndpoints` `POST`/`PUT` trả plaintext `Password` và lưu DB chưa mã hóa; `OrderExportAndT3Service` & `ProxyEndpoints` & `DeviceEndpoints` thiếu SSRF/token/APK/serial validation; `ExternalSocks5Proxy`/`ExternalHttpProxy`/`DcomHiLinkProxy` log secret URL/cookie; `ProxyEndpoints` thiếu `ProxyAssignmentLock`; `SessionResetEndpoints` dùng `CancellationToken.None` | Đã mã hóa DPAPI (`ProxySecretProtector`), mask password trả về ở mọi endpoint, chặn SSRF (`SecurityValidation`), thêm filter validate `serial` trên `/api/devices/*`, redact URL log & fail-fast HTTP 401/403/429, đồng bộ `ProxyAssignmentLock` |
| **RC-06** | **High** | Frontend Auth & UX | `index.html` và `control-center.js` hardcode `'dev-api-key-local'`; nhiều form/nút bấm không khóa in-flight dễ double-submit | Đã gỡ `'dev-api-key-local'` khỏi frontend, bổ sung `withActionLock` + `KEY_QUEUES` + `inflightFeedback` và listener `OnAuthSessionUpdated` |
| **RC-07** | **Medium** | Transitive Dependencies | `dotnet list package --vulnerable --include-transitive` báo CVE ở `SQLitePCLRaw.lib.e_sqlite3 2.1.11` và `System.Security.Cryptography.Pkcs/Xml 9.0.0` (đến từ package transitive) | Đã ghi nhận đầy đủ trong `08-SECURITY-AND-DEPENDENCY-AUDIT.md` để pin/nâng ở bước release có kiểm soát kết nối NuGet |
