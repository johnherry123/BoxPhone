# BoxPhone

Điều khiển và quản lý đội điện thoại Android qua USB (ADB + scrcpy), có proxy/tunnel chống rò IP,
đọc màn hình bằng Vision, và các nghiệp vụ Shopee (đơn hàng, đối soát T3, reset phiên).

Xem kiến trúc chi tiết ở [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), workflow ở [docs/WORKFLOWS.md](docs/WORKFLOWS.md)
và công cụ ngoài (FFmpeg, scrcpy-server, sing-box) ở [tools/README.md](tools/README.md).

## Chạy nhanh

```bat
Start-BoxPhone.bat
```

Mở <http://localhost:5215>. Build và test thủ công:

```powershell
dotnet build BoxPhone.slnx
dotnet test tests/BoxPhone.Tests
```
