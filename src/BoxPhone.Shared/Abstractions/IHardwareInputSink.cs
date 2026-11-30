using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>Nhận lệnh đầu vào phần cứng (UHID / eventX). KHÔNG dùng adb shell input.</summary>
public interface IHardwareInputSink
{
    ValueTask InjectTouchAsync(HardwareTouch touch, CancellationToken ct = default);
    ValueTask InjectKeyAsync(HardwareKey key, CancellationToken ct = default);
}
