namespace BoxPhone.Shared.Models;

/// <summary>Một đơn vị H.264 NAL unit nhận được từ scrcpy-server.</summary>
public sealed record H264NalUnit(
    ReadOnlyMemory<byte> Data,
    long                 PresentationTimestampUs,
    bool                 IsKeyFrame,
    int                  Width,
    int                  Height
);
