# Kiến trúc BoxPhone

## Sơ đồ tầng

```mermaid
flowchart TD
    Server["BoxPhone.Server<br/>Host web: Endpoints, Hubs, Auth, wwwroot, DI"]
    App["BoxPhone.Application<br/>Use-case: Orders, SessionReset, mạng/thiết bị"]
    Runtime["BoxPhone.Runtime<br/>Actor, Workflow, StateMachine, Humanizer"]
    Android["BoxPhone.Android<br/>ADB, scrcpy, lệnh shell Android"]
    Net["BoxPhone.Networking<br/>Proxy, Tunnel, KillSwitch, IpVerification"]
    Vision["BoxPhone.Vision<br/>H.264, OpenCV, ONNX"]
    Infra["BoxPhone.Infrastructure<br/>EF Core + SQLite"]
    Shared["BoxPhone.Shared<br/>Models + Contracts thuần"]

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

`Server` còn tham chiếu các project dưới vì nó là composition root (đăng ký DI), nhưng không chứa nghiệp vụ.

## Quy tắc phụ thuộc

1. Chỉ phụ thuộc xuống dưới. Các project cùng tầng (`Runtime`, `Android`, `Networking`, `Vision`, `Infrastructure`) **không** tham chiếu nhau.
2. Chỉ `BoxPhone.Server` được biết ASP.NET (HTTP, SignalR, WebSocket). Các tầng khác giao tiếp ra UI qua
   `ITelemetryPublisher` (Application) và các interface trong `Shared`.
3. Tầng thấp nói chuyện với nhau bằng hợp đồng trong `Shared` (ví dụ `IIpAuditor`, `IKillSwitch`, `IUpstreamProxy`),
   không dùng class cụ thể của project khác.
4. Mọi chuỗi lệnh shell Android nằm trong `BoxPhone.Android/Commands/` (`RadioCommands`, `ProxyCommands`,
   `ClockCommands`, `AppCommands`, `QuickActionCommands`). `Shared` chỉ chứa chính sách, không chứa lệnh shell.

Các quy tắc 1–2 được kiểm tra tự động bởi `tests/BoxPhone.Tests/Architecture/ArchitectureTests.cs`.

## Từng project

| Project | Vai trò | Thành phần chính |
|---|---|---|
| `Shared` | Hợp đồng và mô hình dùng chung | `Abstractions/` (interface), `Models/` (record, enum), `NetworkLinkPolicy` |
| `Android` | Nói chuyện với điện thoại | `Adb/`, `Scrcpy/` (kèm `ScrcpyControlRegistry`), `Port/`, `Bootstrapping/` (RootTProxy, VpnApk), `Commands/` |
| `Networking` | Mạng PC phía proxy | `Upstream/`, `Tunnel/`, `KillSwitch/`, `IpVerification/` |
| `Vision` | Xử lý hình ảnh | `H264FrameDecoder`, `YoloOnnxVisionEngine`, `PaddleOcrOnnxEngine`, `Streaming/` |
| `Runtime` | Điều khiển thiết bị theo thời gian thực | `Actors/`, `StateMachine/`, `Workflow/`, `Humanizer/`, `CircuitBreaker/` |
| `Infrastructure` | Lưu trữ | `Persistence/` (DbContext, Entities, `DatabaseInitializer`) |
| `Application` | Nghiệp vụ điều phối | `Orders/`, `SessionReset/`, `Services/` (mạng PC-USB, transport thật, watchdog, đồng bộ giờ, khôi phục radio) |
| `Server` | Giao diện web | `Api/` (+ `Contracts/`), `Hubs/`, `Auth/`, `Hosting/`, `Services/` (SignalR, WebSocket video) |

## Luồng chính

- **Cấp mạng cho máy:** `Api/DeviceEndpoints` → `PcUsbNetworkCoordinator` (Application) → `RootTProxyBootstrapper` /
  `VpnApkBootstrapper` (Android) + `HardKillSwitch` và `IpAuditorService` (Networking).
- **Reset phiên 6 bước:** `Api/SessionResetEndpoints` → `DeviceSessionResetOrchestrator` (Application) →
  `ISessionResetHardwareOperations` (ADB) → tiến độ đẩy ra UI qua `ITelemetryPublisher`.
- **Đơn hàng Shopee:** clipboard từ máy → `OrderCaptureCoordinator` → `BoxPhoneDbContext` → `OnNewOrderCaptured` tới trình duyệt.

## An toàn radio của điện thoại

Chế độ zero-leak tắt Wi-Fi và dữ liệu di động (`RadioCommands.DisableAll`). Để máy không bị bỏ lại không có mạng,
`RadioRestoreService` bật lại Wi-Fi và dữ liệu khi server dừng (`BoxPhone:RestoreRadiosOnShutdown`, mặc định `true`)
và có endpoint `POST /api/devices/{serial}/restore-radios`.

## Việc còn lại (nợ kiến trúc)

- Endpoint trong `Server/Api` vẫn truy vấn `BoxPhoneDbContext` trực tiếp. Bước tiếp theo là đưa truy vấn vào
  các service/repository của `Application` (ưu tiên `ProxyEndpoints`, `OrderEndpoints`).
- `DeviceSessionResetOrchestrator` (hơn 1100 dòng) nên tách theo 6 bước.
- `Bootstrapping/` vẫn nằm trong `Android` vì chỉ dùng ADB. Nếu sau này cần dùng chung với `Networking`, đưa vào `Application`.
