namespace BoxPhone.Shared.Models;

/// <summary>Kết quả phát hiện từ ONNX.</summary>
public sealed record DetectionResult(
    string     ClassName,
    float      Confidence,
    RectangleF BoundingBox   // Chuẩn hóa [0..1]
);
