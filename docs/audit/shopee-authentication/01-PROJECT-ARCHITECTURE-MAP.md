# Project Architecture Map (Phase 1)

## 1. Cấu trúc giải pháp (.NET 10 — Clean Layering)

`ArchitectureTests` cưỡng chế đồ thị phụ thuộc một chiều:

```text
BoxPhone.Server (ASP.NET Core Web Host, Minimal APIs, SignalR, WebSocket, wwwroot UI)
  └── BoxPhone.Application (Orchestration, Auth Session, Session Reset, Orders, Proxy/USB Coordinators)
        ├── BoxPhone.Runtime (DeviceActor, DeviceFleetManager, StateMachine, CircuitBreaker, WorkflowEngine, Humanizer)
        ├── BoxPhone.Android (ADB SmartSocket, Scrcpy Control/Video, Bootstrappers, Shell Commands)
        ├── BoxPhone.Networking (HardKillSwitch, Socks5TunnelBridge, Upstream Proxies, AsnValidator, IpAuditorService)
        ├── BoxPhone.Vision (YoloOnnxVisionEngine, PaddleOcrOnnxEngine, H264FrameDecoder, CaptchaCircuitBreaker)
        └── BoxPhone.Infrastructure (EF Core SQLite BoxPhoneDbContext, Entities)
              └── BoxPhone.Shared (Models, Abstractions, ShopeeAuthModels, SecurityValidation)
```

- Các tầng dưới `BoxPhone.Server` **không** được tham chiếu `Microsoft.AspNetCore.*` hay gọi chéo ngang hàng. Quy tắc này tiếp tục được `ArchitectureTests` kiểm chứng pass sau chỉnh sửa.

---

## 2. Bản đồ thành phần xác thực, phiên & giao tiếp Shopee thực tế

| Vai trò trong luồng đăng nhập / phiên | Thành phần thực tế | Tệp nguồn chính |
|---|---|---|
| **Khởi tạo tương tác đăng nhập** | Operator qua WebUI Studio hoặc kịch bản Workflow DSL | [index.html](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/wwwroot/index.html), [control-center.js](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/wwwroot/js/control-center.js), [WorkflowEngine.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Runtime/Workflow/WorkflowEngine.cs) |
| **Quản lý trạng thái phiên OTP & Guard** | `ShopeeAuthSessionManager` + API `/api/devices/{serial}/auth-session/*` | [ShopeeAuthSessionManager.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Application/Auth/ShopeeAuthSessionManager.cs), [AuthSessionEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/AuthSessionEndpoints.cs) |
| **Truyền thao tác chạm / nhập OTP vào Android** | `DeviceHub` WebSocket / HTTP `/paste` & `/key` → `ScrcpyControlSocket` (UHID + Clipboard) | [ScrcpyControlSocket.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Android/Scrcpy/ScrcpyControlSocket.cs), [DeviceEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/DeviceEndpoints.cs) |
| **Cấp phát & cách ly mạng (Proxy Fake IP)** | `HardKillSwitch` + `PcUsbNetworkCoordinator` + `DynamicDeviceUpstreamProxy` + `ProxyAutoRotationService` | [HardKillSwitch.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Networking/KillSwitch/HardKillSwitch.cs), [PcUsbNetworkCoordinator.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Application/Services/PcUsbNetworkCoordinator.cs), [ProxyAutoRotationService.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Application/Services/ProxyAutoRotationService.cs) |
| **Nhận diện Captcha / F00 / F01** | `YoloOnnxVisionEngine` + `VisionMonitoringService` → `DeviceActor` → `TelemetryBroadcastService` | [YoloOnnxVisionEngine.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Vision/YoloOnnxVisionEngine.cs), [VisionMonitoringService.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Application/Services/VisionMonitoringService.cs), [DeviceActor.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Runtime/Actors/DeviceActor.cs), [TelemetryBroadcastService.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Services/TelemetryBroadcastService.cs) |
| **Đóng phiên & Reset danh tính phiên mới** | 6-Step Session Reset (`DeviceSessionResetOrchestrator`) | [DeviceSessionResetOrchestrator.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Application/SessionReset/DeviceSessionResetOrchestrator.cs), [SessionResetEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/SessionResetEndpoints.cs) |
| **Xác thực nội bộ BoxPhone (Server Auth)** | `ApiKeyMiddleware` (`X-Api-Key`, `Authorization: Bearer`, single-use `?ws_ticket=`), `ShareEndpoints`, `OrderEndpoints` (T3 token), `SecretGuard` | [ApiKeyMiddleware.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Auth/ApiKeyMiddleware.cs), [SecretGuard.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Auth/SecretGuard.cs) |
| **Tác vụ nền chạy song song** | `DeviceFleetManager`, `ProxyAutoRotationService`, `ReverseTunnelWatchdog`, `DeviceClockSyncService`, `VisionMonitoringService`, `TelemetryBroadcastService`, `OrderCaptureCoordinator`, `OrderTrackingBackgroundService`, `PublicShareTunnelService` | [CoreServiceExtensions.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Hosting/CoreServiceExtensions.cs) |

---

## 3. Tất cả Entry Point liên quan đến Authentication (trực tiếp & gián tiếp)

1. **Quản trị Server BoxPhone**:
   - `X-Api-Key` / `Authorization: Bearer` qua [ApiKeyMiddleware.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Auth/ApiKeyMiddleware.cs).
   - `POST /api/auth/ws-ticket` ([EndpointExtensions.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Hosting/EndpointExtensions.cs)) cấp ticket dùng 1 lần cho SignalR/WebSocket.
2. **Phiên đăng nhập Shopee trên thiết bị**:
   - REST Control: `/api/devices/{serial}/auth-session/{start,otp-request,otp-sent,otp-verify,complete,outcome,cancel,reset,post-login-ready}` ([AuthSessionEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/AuthSessionEndpoints.cs)).
   - Input trực tiếp: WebSocket `/ws/stream/{serial}`, SignalR `/hub/device` & `/hubs/device`, REST `POST /api/devices/{serial}/paste`, `/key`, `/open-url`, `/workflow/start`.
   - Khóa mạng & Đổi danh tính: `POST /api/devices/{serial}/network-mode`, `/rotate-ip`, `/reset-session`, `/api/devices/batch-reset-session`.
   - Gắn username hiển thị: `POST /api/orders/accounts` ([OrderEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/OrderEndpoints.cs)).
3. **Truy cập khách hàng & Đối tác T3**:
   - `/api/customer/{shareId}/*` ([ShareEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/ShareEndpoints.cs)) và `/api/t3/*` ([OrderEndpoints.cs](file:///d:/APPLICATION%20CODE/BoxPhone/src/BoxPhone.Server/Api/OrderEndpoints.cs)).
