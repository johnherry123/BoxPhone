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
    private readonly Lock   _rngLock = new();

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
    private const double CooldownScaleTheta = 15_000.0; // scale = 1/rate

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
        float bx = float.IsFinite(bbox.X) ? bbox.X : 0f;
        float by = float.IsFinite(bbox.Y) ? bbox.Y : 0f;
        float bw = float.IsFinite(bbox.Width)  && bbox.Width  > 0f ? bbox.Width  : 0f;
        float bh = float.IsFinite(bbox.Height) && bbox.Height > 0f ? bbox.Height : 0f;

        float cx = bx + bw / 2f;
        float cy = by + bh / 2f;

        double sigmaX = bw * TouchSigmaFactor;
        double sigmaY = bh * TouchSigmaFactor;

        double offsetX, offsetY;
        int pressure;
        lock (_rngLock)
        {
            (double gx, double gy) = BoxMullerUnsafe();
            offsetX  = gx * sigmaX;
            offsetY  = gy * sigmaY;
            pressure = _rng.Next(140, 221);
        }

        // Safe clamp: 75% inner zone = ±37.5% from center
        float halfW = bw * (float)SafeZone / 2f;
        float halfH = bh * (float)SafeZone / 2f;

        float finalX = Math.Clamp((float)(cx + offsetX), cx - halfW, cx + halfW);
        float finalY = Math.Clamp((float)(cy + offsetY), cy - halfH, cy + halfH);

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
        double gx;
        lock (_rngLock)
            (gx, _) = BoxMullerUnsafe();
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
        float fx = float.IsFinite(from.X) ? Math.Clamp(from.X, 0f, 1f) : 0.5f;
        float fy = float.IsFinite(from.Y) ? Math.Clamp(from.Y, 0f, 1f) : 0.5f;
        float tx = float.IsFinite(to.X)   ? Math.Clamp(to.X,   0f, 1f) : 0.5f;
        float ty = float.IsFinite(to.Y)   ? Math.Clamp(to.Y,   0f, 1f) : 0.5f;
        var p0 = new PointF(fx, fy);
        var p3 = new PointF(tx, ty);

        int minSteps = Math.Max(1, profile.MinStepCount);
        int maxSteps = Math.Max(minSteps, profile.MaxStepCount);

        lock (_rngLock)
        {
            int stepCount = _rng.Next(minSteps, maxSteps + 1);
            var result    = new List<(HardwareTouch, TimeSpan)>(stepCount + 2);

            // Control point jitter proportional to swipe span in normalized [0..1] space
            float spanX   = Math.Abs(p3.X - p0.X);
            float spanY   = Math.Abs(p3.Y - p0.Y);
            float jitterX = Math.Max(spanX, 0.05f) * 0.02f;
            float jitterY = Math.Max(spanY, 0.05f) * 0.02f;

            // Cubic Bezier control points with biological lateral deviation
            float cp1t = (float)(_rng.NextDouble() * 0.3 + 0.15); // t∈[0.15..0.45]
            float cp2t = (float)(_rng.NextDouble() * 0.3 + 0.55); // t∈[0.55..0.85]

            (double bx1, double by1) = BoxMullerUnsafe();
            (double bx2, double by2) = BoxMullerUnsafe();

            float cp1x = Math.Clamp(Lerp(p0.X, p3.X, cp1t) + (float)(bx1 * jitterX * 3), 0f, 1f);
            float cp1y = Math.Clamp(Lerp(p0.Y, p3.Y, cp1t) + (float)(by1 * jitterY * 3), 0f, 1f);
            float cp2x = Math.Clamp(Lerp(p0.X, p3.X, cp2t) + (float)(bx2 * jitterX * 3), 0f, 1f);
            float cp2y = Math.Clamp(Lerp(p0.Y, p3.Y, cp2t) + (float)(by2 * jitterY * 3), 0f, 1f);

            // DOWN at start
            result.Add((new HardwareTouch(0, p0.X, p0.Y,
                        _rng.Next(150, 220), TouchPhase.Begin), TimeSpan.Zero));

            // MOVE events along Bezier curve
            for (int i = 1; i <= stepCount; i++)
            {
                double t      = (double)i / (stepCount + 1);
                double easedT = EaseOutQuintic(t, profile.AccelPhaseFraction, profile.DecelPhaseFraction);

                (float bxp, float byp) = CubicBezier(p0, cp1x, cp1y, cp2x, cp2y, p3, (float)easedT);

                // Micro-tremor: Gaussian sub-pixel noise
                (double mx, double my) = BoxMullerUnsafe();
                float microX = (float)(mx * jitterX * 0.15);
                float microY = (float)(my * jitterY * 0.15);

                double speedFactor = GetSpeedFactor(t, profile.AccelPhaseFraction, profile.DecelPhaseFraction);
                int    delayMs     = Math.Max(0, (int)(speedFactor * _rng.Next(StepMinMs, StepMaxMs + 1)));

                int pressure = (int)(200 - 60 * t + _rng.Next(-10, 11));
                pressure = Math.Clamp(pressure, 120, 230);

                result.Add((new HardwareTouch(
                            0,
                            Math.Clamp(bxp + microX, 0f, 1f),
                            Math.Clamp(byp + microY, 0f, 1f),
                            pressure,
                            TouchPhase.Move),
                            TimeSpan.FromMilliseconds(delayMs)));
            }

            // UP at end
            result.Add((new HardwareTouch(0, p3.X, p3.Y, 0, TouchPhase.End),
                        TimeSpan.FromMilliseconds(_rng.Next(5, 15))));

            return result;
        }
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
        lock (_rngLock)
        {
            return type switch
            {
                WorkflowActionType.TapButton       => TimeSpan.FromMilliseconds(SampleGammaUnsafe(1.5, 100)),
                WorkflowActionType.ReadShortText   => TimeSpan.FromMilliseconds(SampleGammaUnsafe(2.0, 180)),
                WorkflowActionType.NavigationWait  => TimeSpan.FromMilliseconds(SampleGammaUnsafe(2.0, 250)),
                WorkflowActionType.ReadLongText    => TimeSpan.FromMilliseconds(SampleGammaUnsafe(2.5, 500)),
                WorkflowActionType.FillFormField   => TimeSpan.FromMilliseconds(SampleGammaUnsafe(3.0, 600)),
                WorkflowActionType.CheckoutConfirm => TimeSpan.FromMilliseconds(SampleGammaUnsafe(3.0, 900)),
                WorkflowActionType.SessionCooldown => TimeSpan.FromMilliseconds(SampleGammaUnsafe(CooldownShapeK, CooldownScaleTheta)),
                _ => TimeSpan.FromMilliseconds(300)
            };
        }
    }

    // =========================================================================
    // Math helpers
    // =========================================================================

    private (double x, double y) BoxMullerUnsafe()
    {
        double u1  = Math.Max(1e-12, 1.0 - _rng.NextDouble());
        double u2  = 1.0 - _rng.NextDouble();
        double mag = Math.Sqrt(-2.0 * Math.Log(u1));
        return (mag * Math.Cos(2 * Math.PI * u2),
                mag * Math.Sin(2 * Math.PI * u2));
    }

    /// <summary>
    /// Marsaglia–Tsang Gamma sampler (shape k, scale θ).
    /// For k < 1: GammaRnd(k) = GammaRnd(k+1) × U^(1/k).
    /// </summary>
    private double SampleGammaUnsafe(double k, double theta)
    {
        if (k < 1.0)
        {
            double u = Math.Max(1e-12, _rng.NextDouble());
            return SampleGammaUnsafe(k + 1.0, theta) * Math.Pow(u, 1.0 / k);
        }

        double d = k - 1.0 / 3.0;
        double c = 1.0 / Math.Sqrt(9.0 * d);
        while (true)
        {
            double x, v;
            do
            {
                (x, _) = BoxMullerUnsafe();
                v = 1.0 + c * x;
            } while (v <= 0);

            v = v * v * v;
            double u = _rng.NextDouble();
            if (u < 1.0 - 0.0331 * (x * x) * (x * x)) return d * v * theta;
            if (Math.Log(Math.Max(1e-12, u)) < 0.5 * x * x + d * (1.0 - v + Math.Log(v))) return d * v * theta;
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
        t = Math.Clamp(t, 0.0, 1.0);
        double a = Math.Clamp(accel, 0.0f, 0.49f);
        double d = Math.Clamp(decel, 0.0f, 0.49f);
        if (a + d > 1.0)
        {
            double scale = 1.0 / (a + d);
            a *= scale;
            d *= scale;
        }

        if (a > 0.0 && t < a)
        {
            double tn = t / a;
            return a * tn * tn; // ease-in
        }
        if (d > 0.0 && t > 1.0 - d)
        {
            double dt = (1.0 - t) / d;
            return 1.0 - d * Math.Pow(dt, 5); // monotonic ease-out quintic
        }
        return t; // linear plateau
    }

    private static double GetSpeedFactor(double t, float accel, float decel)
    {
        double a = Math.Clamp(accel, 0.01f, 0.49f);
        double d = Math.Clamp(decel, 0.01f, 0.49f);
        if (a + d > 1.0)
        {
            double scale = 1.0 / (a + d);
            a *= scale;
            d *= scale;
        }

        if (t < a)     return 1.0 + (1.0 - t / a)         * 1.5; // slow start
        if (t > 1 - d) return 1.0 + (t - (1 - d)) / d     * 1.5; // slow end
        return 0.6; // fast middle
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
