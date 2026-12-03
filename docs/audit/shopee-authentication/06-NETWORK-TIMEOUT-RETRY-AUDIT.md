# Network, Timeout, Retry & Rate-Limit Audit (Phase 6)

## 1. Cấu hình Timeout, Keep-Alive & HTTP Clients toàn dự án

| Thành phần | Client / Transport | Timeout & Chính sách | Vấn đề cũ & Cách khắc phục |
|---|---|---|---|
| **`ExternalSocks5Proxy`** | Static `SocketsHttpHandler` (`PooledConnectionLifetime=5m`, `MaxConnectionsPerServer=64`), `HttpClient.Timeout=25s` | Kết nối SOCKS5 + gọi link reset IP | Trước sửa: log nguyên `ResetLinkUrl` (có thể chứa API key); không parse header `Retry-After`; retry cả khi 401/403/429. Đã sửa: validate SSRF (`OutboundUrlPolicy.ProxyResetLink`), redact URL trong log, dừng ngay trên `401/403/407`, parse `Retry-After` (<= 65s) và fail-fast trên `429`. |
| **`ExternalHttpProxy`** | Static `SocketsHttpHandler` (`PooledConnectionLifetime=5m`, `MaxConnectionsPerServer=64`), `HttpClient.Timeout=25s` | HTTP CONNECT + gọi link reset | Trước sửa: bỏ qua hoàn toàn `resp.StatusCode` của link reset và ngủ chờ 6x2s polling IP cũ dù API báo lỗi `401`/`403`/`429`. Đã sửa: kiểm tra URL hợp lệ, redact log URL, trả thất bại ngay khi HTTP `401/403/407/429` hoặc exception kết nối link reset. |
| **`DcomHiLinkProxy`** | Per-rotation `HttpClient` + `CookieContainer` gắn NIC cục bộ | Gọi HiLink API (`192.168.8.1`) | Trước sửa: log debug nguyên `tokInfo` và `sesInfo` cookie. Đã sửa: loại bỏ giá trị token/session khỏi log debug. |
| **`ProxyAutoRotationService`** | Loop 20s (`BackgroundService`) | Auto-rotate theo phút + self-heal KillSwitch + probe telemetry 120s | Trước sửa: mỗi 20s tự gọi lại `ApplyAndVerifyDeviceNetworkAsync` vô hạn nếu proxy bị lỗi / `KillSwitch Active`, tạo bão request tới `ip-api.com` (giới hạn 45 req/phút). Đã sửa: áp dụng backoff lũy thừa (`20s -> 40s -> 80s -> 160s -> max 300s`) per serial; đồng thời hoãn xoay/probe khi phiên OTP đang active. |
| **`PcUsbNetworkCoordinator`** | `DirectProbeHttp` (`Timeout=8s`) | Kiểm tra WAN IP & `ip-api.com` + tunnel ADB | Giữ nguyên `ForceStop` + `KillSwitch` khi thực sự xoay IP ngoài phiên OTP; public hóa `ProxyAssignmentLock`. |
| **`OrderExcelAndT3Service`** | `SharedHttp` (`Timeout=25s`) | Gửi file `.xlsx` Telegram + HMAC JSON Webhook | Đã bổ sung kiểm tra định dạng token Telegram (`IsValidTelegramBotToken`) và chống SSRF `ValidateOutboundHttpUrlAsync` trước khi gọi HTTP. |
| **`SessionResetEndpoints`** | Single & Batch reset | Pipeline 6 bước có ADB & IP rotation | Trước sửa: `POST /api/devices/{serial}/reset-session` truyền `CancellationToken.None` nên không hủy sạch khi shutdown host. Đã sửa: truyền `lifetime.ApplicationStopping` đồng nhất với endpoint batch. |

---

## 2. Nguyên tắc Retry & Chống Storm áp dụng cho xác thực OTP

- **Tuyệt đối không auto-retry OTP**: Cả tầng UI (`control-center.js`) lẫn tầng ứng dụng (`ShopeeAuthSessionManager`) đều **không** tự động gửi lại yêu cầu OTP hoặc tự động xác minh OTP lại sau lỗi.
- **Retry-After & Backoff**:
  - `ExternalSocks5Proxy` đọc `resp.Headers.RetryAfter` (`Delta` hoặc `Date`) và cooldown text body (`1..65s`).
  - `ProxyAutoRotationService` tăng dần chu kỳ self-heal (`20s..300s`).
  - `ShopeeAuthSessionManager` ghi nhận `SuggestedCooldown` cho `429 RateLimited`, `F00/F01` (15 phút khuyến nghị), `5xx` (2 phút) và vô hiệu hóa tự động hóa (`BlocksAutomation=true`).
- **Xử lý Timeout (`408`)**: Đánh dấu `NETWORK_TIMEOUT_OUTCOME_UNKNOWN`, yêu cầu người dùng kiểm tra trạng thái thực tế trên màn hình Shopee trước khi thao tác tiếp.
