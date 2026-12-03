# Concurrency, Race Condition & State Consistency Audit (Phase 5)

## 1. Các lỗi đồng bộ hóa & Race Condition đã phát hiện và khắc phục

### Race-01: Chèn ký tự khi nhập OTP / văn bản đồng thời (`ScrcpyControlSocket`)
- **Hiện tượng**: `SendTextSmartAsync` gửi từng ký tự ASCII qua UHID với độ trễ ~117ms mỗi ký tự và chỉ lock `_writeLock` bên trong mỗi lệnh `SendRawAsync`. Khi 2 request `/paste` hoặc sync đa thiết bị chạy song song, ký tự của chuỗi A và B xen kẽ nhau (ví dụ `123456` + `ABCDEF` thành `1A2B...`).
- **Sửa lỗi**: Bổ sung `_textSequenceLock` (`SemaphoreSlim(1,1)`) bao trọn toàn bộ `SendTextSmartAsync` trong [ScrcpyControlSocket.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Android/Scrcpy/ScrcpyControlSocket.cs) và thêm `KEY_QUEUES` trong [control-center.js](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/wwwroot/js/control-center.js) bên cạnh `PASTE_QUEUES`.
- **Kiểm chứng**: Test `ScrcpyControlSocket_SendTextSmartAsync_SerializesConcurrentOtpWrites` chạy song song `"1111"` và `"2222"` xác nhận 0 byte bị xen kẽ.

### Race-02: Giải phóng sớm `CancellationTokenSource` trong `DeviceActor.Start` / `DisposeAsync`
- **Hiện tượng**: Phát hiện trực tiếp bởi bài test `BroadcastAsync_SendsToAllActors`: `Start()` truyền lambda `() => MessageLoopAsync(_cts.Token)` vào `Task.Run` trong khi `DisposeAsync()` gọi `_cts.Dispose()` **trước** `await _loopTask`. Khi thread pool chậm khởi chạy lambda, `_cts.Token` ném `ObjectDisposedException`.
- **Sửa lỗi**: Capture `CancellationToken ct = _cts.Token;` trước khi tạo `Task.Run`, và dời `_cts?.Dispose()` xuống **sau khi** đã `await _loopTask` và `await _visionTask` trong [DeviceActor.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Runtime/Actors/DeviceActor.cs).

### Race-03: Race giữa API CRUD Proxy (`ProxyEndpoints`) và `PcUsbNetworkCoordinator`
- **Hiện tượng**: `POST /api/proxies/{id}/assign/{serial}`, `DELETE /api/proxies/{id}`, `PUT /api/proxies/{id}` và `POST /api/proxies/smart-setup` cập nhật `AssignedProxyId` trên SQLite mà không giữ `PcUsbNetworkCoordinator.ProxyAssignmentLock`, có thể xung đột với `PcUsbNetworkCoordinator` và `RealDeviceTransportFactory` đang đọc/ghi trạng thái proxy cùng lúc.
- **Sửa lỗi**: Mở khóa truy cập `public static readonly SemaphoreSlim ProxyAssignmentLock` tại [PcUsbNetworkCoordinator.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Application/Services/PcUsbNetworkCoordinator.cs); đồng bộ tất cả thao tác DB trong [ProxyEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/ProxyEndpoints.cs) qua lock này, sau đó **giải phóng lock trước khi gọi** `ApplyAndVerifyDeviceNetworkAsync` để tránh self-deadlock (vì bên trong hàm đó cũng acquire `ProxyAssignmentLock`).

### Race-04: State Machine & Telemetry bỏ sót `CaptchaDetected` từ `Idle`/`Ready`
- **Hiện tượng**: Khi người dùng thao tác thủ công trên UI (actor ở `Idle`/`Ready`), nếu Vision/CircuitBreaker kích hoạt `CaptchaDetected`, `DeviceLifecycleStateMachine` ném `InvalidOperationException` nội bộ và rớt về `Faulted`; thêm vào đó `ResetCircuitBreaker` gọi `Fire(OperatorReset)` không kiểm tra `CanFire`, và `TelemetryBroadcastService` không phát sự kiện cho `ErrorCodeFound`/`CircuitBreakerTripped`.
- **Sửa lỗi**: Bổ sung permit `CaptchaDetected` trên `Idle` & `Ready`, `.Ignore(CaptchaDetected)` trên `CaptchaDetected` trong [DeviceLifecycleStateMachine.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Runtime/StateMachine/DeviceLifecycleStateMachine.cs), check `CanFire` trước `OperatorReset`, và broadcast đủ cả 4 loại alert khẩn cấp trong [TelemetryBroadcastService.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Services/TelemetryBroadcastService.cs).

### Race-05: Thiếu State Guard chống submit trùng OTP & UI Double-Submit
- **Hiện tượng**: Các nút submit đăng nhập, reset phiên, import proxy, tạo share, tạo token T3, gửi T3, phản hồi đối soát chưa có in-flight lock ở JS/HTML; phía backend cũng thiếu kiểm tra trạng thái hợp lệ của phiên OTP.
- **Sửa lỗi**:
  - Backend: `ShopeeAuthSessionManager` dùng `SemaphoreSlim(1,1)` per serial + kiểm tra trạng thái nghiêm ngặt cho `Start`, `OtpRequest`, `OtpSent`, `OtpVerify`, `Complete`, trả `409 Conflict` cho thao tác trùng hoặc trái trạng thái.
  - Frontend: Bọc `withActionLock` tại [control-center.js](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/wwwroot/js/control-center.js) và `inflightFeedback` tại [reconcile.html](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/wwwroot/reconcile.html).

---

## 2. Ma trận trạng thái & Tác vụ nền liên kết

| Thành phần | Khi phiên OTP Active (`AuthenticationPending` .. `OtpExpired`) | Khi có lỗi `F00` / `F01` / `CAPTCHA` / `429` | Khi `Authenticated` |
|---|---|---|---|
| `ProxyAutoRotationService` | **Hoãn** mọi auto-rotate & probe | Hoãn khi `VerificationRequired` / `OtpExpired`; giữ backoff khi KillSwitch khóa | Hoạt động bình thường |
| `DeviceEndpoints /workflow/start` | **Chặn `409`** | **Chặn `409`** (+ `DeviceCircuitBreaker` Open) | Cho phép chạy |
| `DeviceEndpoints /rotate-ip` | **Chặn `409`** | Cho phép theo tác vụ xử lý của operator | Cho phép |
| `DeviceSessionResetOrchestrator` | Tự động hủy/reset trạng thái auth về `Idle` & gỡ Pin trước khi reset 6 bước | Giải phóng trạng thái auth về `Idle` | Đưa thiết bị về phiên mới sạch (`Ready`) |
