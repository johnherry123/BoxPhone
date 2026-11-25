// ===========================================================================
// BoxPhone.Runtime.Humanizer — HumanizerEngine (Full Production)
//
// Mô phỏng sinh trắc học hành vi người thật:
//   1. SampleBoundingBoxTarget  — Box-Muller Gaussian, σ=0.14×dim, clamp 75%
//   2. SampleTouchPoint         — alias của trên (IHumanizerEngine compat)
//   3. GenerateTouchHoldDuration— Log-Normal [48ms..118ms]
//   4. SampleHoldDuration       — alias
//   5. GenerateBezierSwipePath  — Cubic Bezier + Ease-Out Quintic + 8–14ms steps
//   6. SampleSwipeSequence      — alias (IHumanizerEngine compat)
//   7. SampleThinkTimeMs        — Gamma distribution (shape=2, rate=1/300) + Session Cooldown
// ===========================================================================
namespace BoxPhone.Runtime.Humanizer;

/// <summary>
/// Workflow action type — dùng để hiệu chỉnh thời gian suy nghĩ.
/// </summary>
public enum WorkflowActionType
{
    ReadShortText,      // ~200–500ms
    ReadLongText,       // ~800–2500ms (heavy tail)
    FillFormField,      // ~1000–3000ms
    NavigationWait,     // ~300–800ms
    CheckoutConfirm,    // ~1200–4000ms (người dùng đọc kỹ)
    SessionCooldown,    // ~30s–120s nghỉ giải lao
    TapButton,          // ~50–200ms (nhanh)
}

/// <summary>
/// Engine sinh tọa độ, quỹ đạo chạm và thời gian mô phỏng sinh học.
/// Thread-safe: mỗi instance có Random riêng (KHÔNG dùng Random.Shared).
/// </summary>
public sealed class HumanizerEngine : IHumanizerEngine
{
    private readonly Random _rng;

    // Hold time: Log-Normal với µ=ln(72)≈4.277, σ=0.23 → trung vị ≈72ms
    private const double HoldLnMu     = 4.276_666;  // ln(72)
    private const double HoldLnSigma  = 0.23;
    private const double HoldMinMs    = 50.0;
    private const double HoldMaxMs    = 115.0;

    // Touch target: Gaussian σ = dim × SigmaFactor, clamp ±SafeZone×dim/2
    private const double TouchSigmaFactor = 0.14;
    private const double SafeZone         = 0.75; // clamp tới 75% diện tích

    // Bezier step timing: 8–14ms/step (khớp cảm ứng thật)
    private const int StepMinMs = 8;
    private const int StepMaxMs = 14;

    // Session cooldown: Gamma(shape=4, rate=1/900) → trung vị ~54s
    private const double CooldownShapeK     = 4.0;
    private const double CooldownScaleTheta = 900.0; // scale = 1/rate

    public HumanizerEngine(int? seed = null)
    {
        _rng = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    // =========================================================================
    // 1. SampleBoundingBoxTarget — IHumanizerEngine.SampleTouchPoint
    // =========================================================================

    /// <summary>
    /// Sinh điểm chạm Gaussian trong bounding box, σ=0.14×dim, clamp 75% vùng an toàn.
    /// Đảm bảo không bấm đúng viền nút (tránh miss-tap).
    /// </summary>
    public HardwareTouch SampleBoundingBoxTarget(RectangleF bbox, int slotId = 0)
    {
        float cx = bbox.X + bbox.Width  / 2f;
        float cy = bbox.Y + bbox.Height / 2f;

        double sigmaX = bbox.Width  * TouchSigmaFactor;
        double sigmaY = bbox.Height * TouchSigmaFactor;

        (double gx, double gy) = BoxMuller();
        double offsetX = gx * sigmaX;
        double offsetY = gy * sigmaY;

        // Safe clamp: 75% inner zone = ±37.5% from center
        float halfW = bbox.Width  * (float)SafeZone / 2f;
        float halfH = bbox.Height * (float)SafeZone / 2f;

        float finalX = Math.Clamp((float)(cx + offsetX), cx - halfW, cx + halfW);
        float finalY = Math.Clamp((float)(cy + offsetY), cy - halfH, cy + halfH);

        int pressure = _rng.Next(140, 221);
        return new HardwareTouch(slotId, finalX, finalY, pressure, TouchPhase.Begin);
    }

    /// <summary>IHumanizerEngine.SampleTouchPoint — delegates to SampleBoundingBoxTarget.</summary>
    public HardwareTouch SampleTouchPoint(RectangleF boundingBox, int slotId = 0)
        => SampleBoundingBoxTarget(boundingBox, slotId);

    // =========================================================================
    // 2. Hold duration — Log-Normal [48..118ms]
    // =========================================================================

    /// <summary>
    /// Sinh thời gian nhấn giữ theo Log-Normal (µ=ln(72), σ=0.23).
    /// Trung vị ≈72ms, thỉnh thoảng lên 110ms+ để bắt chước ngón tay chậm.
    /// </summary>
    public TimeSpan GenerateTouchHoldDuration()
    {
        (double gx, _) = BoxMuller();
        double lnVal   = HoldLnMu + gx * HoldLnSigma;
        double ms      = Math.Exp(lnVal);
        ms = Math.Clamp(ms, HoldMinMs, HoldMaxMs);
        return TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>IHumanizerEngine.SampleHoldDuration — delegates to GenerateTouchHoldDuration.</summary>
    public TimeSpan SampleHoldDuration() => GenerateTouchHoldDuration();

    // =========================================================================
    // 3. Bezier swipe path — Ease-Out Quintic + 8–14ms steps
    // =========================================================================

    /// <summary>
    /// Tạo chuỗi điểm chạm theo đường cong Cubic Bezier với 2 control point lệch tự nhiên.
    /// Vận tốc: Ease-Out Quintic — nhanh ở 70% đầu, chậm dần cuối hành trình.
    /// Mỗi bước 8–14ms (khớp tần số quét cảm ứng thật).
    /// </summary>
    public IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)> GenerateBezierSwipePath(
        PointF start, PointF end, SwipeProfile? profile = null)
    {
        profile ??= SwipeProfile.Default;
        return SampleSwipeSequence(start, end, profile);
    }

    /// <summary>IHumanizerEngine.SampleSwipeSequence — full Bezier swipe implementation.</summary>
    public IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)> SampleSwipeSequence(
        PointF from, PointF to, SwipeProfile profile)
    {
        int stepCount = _rng.Next(profile.MinStepCount, profile.MaxStepCount + 1);
        var result    = new List<(HardwareTouch, TimeSpan)>(stepCount + 2);

        // Control point jitter: 2% of span (proportional, keeps normalized coords safe)
        float spanX   = Math.Abs(to.X - from.X);
        float spanY   = Math.Abs(to.Y - from.Y);
        float jitterX = Math.Max(spanX, 1f) * 0.02f;
        float jitterY = Math.Max(spanY, 1f) * 0.02f;

        // Cubic Bezier control points with biological lateral deviation
        float cp1t  = (float)(_rng.NextDouble() * 0.3 + 0.15); // t∈[0.15..0.45]
        float cp2t  = (float)(_rng.NextDouble() * 0.3 + 0.55); // t∈[0.55..0.85]

        (double bx1, double by1) = BoxMuller();
        (double bx2, double by2) = BoxMuller();

        float cp1x = Lerp(from.X, to.X, cp1t) + (float)(bx1 * jitterX * 3);
        float cp1y = Lerp(from.Y, to.Y, cp1t) + (float)(by1 * jitterY * 3);
        float cp2x = Lerp(from.X, to.X, cp2t) + (float)(bx2 * jitterX * 3);
        float cp2y = Lerp(from.Y, to.Y, cp2t) + (float)(by2 * jitterY * 3);

        // DOWN at start
        result.Add((new HardwareTouch(0, from.X, from.Y,
                    _rng.Next(150, 220), TouchPhase.Begin), TimeSpan.Zero));

        // MOVE events along Bezier curve
        for (int i = 1; i <= stepCount; i++)
        {
            double t     = (double)i / (stepCount + 1);

            // Ease-Out Quintic: fast start, slow end
            double easedT = EaseOutQuintic(t,
                profile.AccelPhaseFraction, profile.DecelPhaseFraction);

            (float bxp, float byp) = CubicBezier(from, cp1x, cp1y, cp2x, cp2y, to, (float)easedT);

            // Micro-tremor: Gaussian sub-pixel noise (simulates finger shakiness)
            (double mx, double my) = BoxMuller();
            float microX = (float)(mx * jitterX * 0.15);
            float microY = (float)(my * jitterY * 0.15);

            // Timing: slower at accel/decel phases, faster in middle
            double speedFactor = GetSpeedFactor(t, profile.AccelPhaseFraction, profile.DecelPhaseFraction);
            int    delayMs     = (int)(speedFactor * _rng.Next(StepMinMs, StepMaxMs + 1));

            int pressure = (int)(200 - 60 * t + _rng.Next(-10, 11)); // naturally decreasing
            pressure = Math.Clamp(pressure, 120, 230);

            result.Add((new HardwareTouch(0, bxp + microX, byp + microY,
                        pressure, TouchPhase.Move),
                        TimeSpan.FromMilliseconds(delayMs)));
        }

        // UP at end
        result.Add((new HardwareTouch(0, to.X, to.Y, 0, TouchPhase.End),
                    TimeSpan.FromMilliseconds(_rng.Next(5, 15))));

        return result;
    }

    // =========================================================================
    // 4. Think time — Gamma distribution + Session Cooldown
    // =========================================================================

    /// <summary>
    /// Sinh thời gian suy nghĩ trước khi thực hiện action tiếp theo.
    /// Phân phối Gamma(k, θ) với đuôi dài mô phỏng người đọc chậm thỉnh thoảng.
    /// Session Cooldown: nghỉ dài (30–120s) theo chu kỳ.
    /// </summary>
    public TimeSpan SampleThinkTimeMs(WorkflowActionType type)
    {
        return type switch
        {
            WorkflowActionType.TapButton       => TimeSpan.FromMilliseconds(SampleGamma(1.5, 100)),
            WorkflowActionType.ReadShortText   => TimeSpan.FromMilliseconds(SampleGamma(2.0, 180)),
            WorkflowActionType.NavigationWait  => TimeSpan.FromMilliseconds(SampleGamma(2.0, 250)),
            WorkflowActionType.ReadLongText    => TimeSpan.FromMilliseconds(SampleGamma(2.5, 500)),
            WorkflowActionType.FillFormField   => TimeSpan.FromMilliseconds(SampleGamma(3.0, 600)),
            WorkflowActionType.CheckoutConfirm => TimeSpan.FromMilliseconds(SampleGamma(3.0, 900)),
            WorkflowActionType.SessionCooldown => TimeSpan.FromMilliseconds(SampleGamma(CooldownShapeK, CooldownScaleTheta)),
            _ => TimeSpan.FromMilliseconds(300)
        };
    }

    // =========================================================================
    // Math helpers
    // =========================================================================

    private (double x, double y) BoxMuller()
    {
        double u1  = 1.0 - _rng.NextDouble();
        double u2  = 1.0 - _rng.NextDouble();
        double mag = Math.Sqrt(-2.0 * Math.Log(u1));
        return (mag * Math.Cos(2 * Math.PI * u2),
                mag * Math.Sin(2 * Math.PI * u2));
    }

    /// <summary>
    /// Marsaglia–Tsang Gamma sampler (shape k, scale θ).
    /// For k < 1: GammaRnd(k) = GammaRnd(k+1) × U^(1/k).
    /// </summary>
    private double SampleGamma(double k, double theta)
    {
        if (k < 1.0)
        {
            // Reduction: G(k) = G(k+1) × U^(1/k)
            double u = _rng.NextDouble();
            return SampleGamma(k + 1.0, theta) * Math.Pow(u, 1.0 / k);
        }

        // Marsaglia-Tsang (2000)
        double d = k - 1.0 / 3.0;
        double c = 1.0 / Math.Sqrt(9.0 * d);
        while (true)
        {
            double x, v;
            do
            {
                (x, _) = BoxMuller();
                v = 1.0 + c * x;
            } while (v <= 0);

            v = v * v * v;
            double u = _rng.NextDouble();
            if (u < 1.0 - 0.0331 * (x * x) * (x * x)) return d * v * theta;
            if (Math.Log(u) < 0.5 * x * x + d * (1.0 - v + Math.Log(v))) return d * v * theta;
        }
    }

    private static (float x, float y) CubicBezier(
        PointF p0, float cp1x, float cp1y,
        float cp2x, float cp2y, PointF p3, float t)
    {
        float mt = 1 - t;
        float x  = mt * mt * mt * p0.X
                 + 3 * mt * mt * t  * cp1x
                 + 3 * mt * t  * t  * cp2x
                 +           t  * t  * t  * p3.X;
        float y  = mt * mt * mt * p0.Y
                 + 3 * mt * mt * t  * cp1y
                 + 3 * mt * t  * t  * cp2y
                 +           t  * t  * t  * p3.Y;
        return (x, y);
    }

    /// <summary>
    /// Ease-Out Quintic velocity profile:
    ///   accel phase (0..accFrac): t^2 (ramp up)
    ///   plateau (accFrac..1-decFrac): constant high speed
    ///   decel phase (1-decFrac..1): (1-t)^5 reflected (Minimum-Jerk, slow out)
    /// </summary>
    private static double EaseOutQuintic(double t, float accel, float decel)
    {
        if (t < accel)
        {
            double tn = t / accel;
            return accel * tn * tn; // ease-in
        }
        if (t > 1 - decel)
        {
            double dt = (1 - t) / decel;
            return 1 - decel * (1 - Math.Pow(dt, 5)); // ease-out quintic
        }
        return accel + (t - accel); // linear plateau
    }

    private static double GetSpeedFactor(double t, float accel, float decel)
    {
        if (t < accel)     return 1.0 + (1.0 - t / accel)       * 1.5; // slow start
        if (t > 1 - decel) return 1.0 + (t - (1 - decel)) / decel * 1.5; // slow end
        return 0.6; // fast middle
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
