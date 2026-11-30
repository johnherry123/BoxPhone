namespace BoxPhone.Shared.Abstractions;

/// <summary>Hồ sơ cấu hình một thao tác vuốt.</summary>
public sealed record SwipeProfile(
    int   MinStepCount,
    int   MaxStepCount,
    float AccelPhaseFraction,
    float DecelPhaseFraction
)
{
    public static readonly SwipeProfile Default = new(18, 32, 0.25f, 0.30f);
    public static readonly SwipeProfile Fast    = new(10, 18, 0.20f, 0.20f);
}
