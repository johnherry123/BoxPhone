# Shopee Security Compliance & Integration Review (Phase 4)

## 1. Phương thức tích hợp hiện tại của BoxPhone

1. **Không sử dụng API xác thực không chính thức của Shopee**:
   - Kiểm tra toàn bộ codebase xác nhận `BoxPhone` **không** gọi các endpoint ẩn như `api/v4/account/login_by_password`, `api/v2/authentication/...` hay giả lập payload ký mã hóa riêng của Shopee App.
   - Người dùng đăng nhập bằng giao diện chính thức của ứng dụng Shopee (`com.shopee.vn`) trực tiếp trên thiết bị Android thật qua màn hình điều khiển từ xa (`scrcpy`).
2. **Tích hợp ngoài duy nhất liên quan vận đơn**:
   - `SpxExpressTrackingAdapter` truy vấn API tra cứu công khai của SPX Express (`spx.vn`).
3. **Điểm chạm cần lưu ý tuân thủ ranh giới an toàn**:
   - Các kịch bản kiểm tra phần cứng (`tools/Verify-StealthDevice.ps1`) và `DeviceSessionResetOrchestrator` được sử dụng cho quản trị farm thiết bị nội bộ (đặt timezone, locale, làm sạch cache/app data khi chuyển phiên giữa các thiết bị).
   - **Không** bổ sung kỹ thuật né CAPTCHA, giải CAPTCHA tự động, vượt rào giới hạn tài khoản hoặc giả mạo endpoint chính thức của Shopee trong suốt quá trình audit và sửa lỗi.

---

## 2. Những điểm không tương thích/rủi ro đã được chỉnh đốn trong BoxPhone

1. **Tự động xoay IP & `am force-stop com.shopee.vn` giữa lúc nhập OTP**:
   - *Trước sửa*: `ProxyAutoRotationService` kích hoạt xoay IP và giết tiến trình `com.shopee.vn` khi hết chu kỳ phút cấu hình mà không biết người dùng đang tương tác màn hình đăng nhập/OTP hoặc đang ở màn hình xác minh CAPTCHA. Hậu quả là phiên OTP trên app Shopee bị ngắt kết nối đột ngột hoặc đổi IP giữa phiên xác thực — dễ dẫn tới lỗi phiên / yêu cầu xác minh lặp lại.
   - *Sau sửa*: `ShopeeAuthSessionManager` giữ proxy pin lease trong suốt `AuthenticationPending`, `OtpRequesting`, `OtpSent`, `OtpVerifying`, `OtpExpired`, `VerificationRequired`; cron tự động hoãn xoay IP và endpoint xoay IP trả `409 Conflict`.
2. **Chưa dừng Workflow / chưa thông báo khi Vision thấy `F00` / `F01` / CAPTCHA**:
   - *Trước sửa*: `IVisionEngine` không chạy trong runtime thực; ngay cả khi circuit breaker trip khi thiết bị đang `Idle`/`Ready`, FSM không cho phép chuyển sang `CaptchaDetected` và `TelemetryBroadcastService` bỏ rơi sự kiện `ErrorCodeFound`.
   - *Sau sửa*: Phát hiện CAPTCHA hay mã lỗi `F00`/`F01` ngay lập tức khóa workflow tự động (`StopWorkflow` + mở `DeviceCircuitBreaker`), giữ nguyên IP hiện tại và đưa sự kiện ra UI để người thật tự xử lý hoặc dừng thao tác.
3. **Không thử lại OTP tự động ngoài thao tác người dùng**:
   - `ShopeeAuthSessionManager` thực thi `cooldown 60s`, giới hạn tối đa 3 lần gửi OTP và 5 lần thử xác minh cho mỗi mã OTP; chặn mọi retry tự động khi gặp `403`, `408 Timeout`, `429`, `F00`, `F01`.

---

## 3. Khuyến nghị vận hành tuân thủ

- Với các luồng tích hợp dữ liệu đơn hàng/shop quy mô thương mại lâu dài, khuyến nghị từng bước chuyển phần đồng bộ đơn hàng từ thao tác UI sang **Shopee Open Platform (Partner OAuth 2.0 & Order API chính thức)** khi có quyền Partner App hợp lệ.
- Luôn giữ chính sách **dừng tự động hoàn toàn** khi xuất hiện `F00`, `F01`, `CAPTCHA`, hoặc `HTTP 429`; chỉ người vận hành xác minh trực tiếp hoặc chờ hết thời gian hồi chính thức từ phía Shopee mới tiếp tục.
