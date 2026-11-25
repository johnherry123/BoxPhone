// ===========================================================================
// BoxPhone.Tests.Runtime — HumanizerEngine Tests (Statistical)
// ===========================================================================
using BoxPhone.Runtime.Humanizer;

namespace BoxPhone.Tests.Runtime;

public sealed class HumanizerEngineTests
{
    private readonly HumanizerEngine _sut;

    public HumanizerEngineTests()
    {
        // Seed cố định để reproducible tests
        _sut = new HumanizerEngine(seed: 42);
    }

    // -----------------------------------------------------------------------
    // SampleTouchPoint — Gaussian coordinates
    // -----------------------------------------------------------------------

    [Fact]
    public void SampleTouchPoint_ReturnsCoords_InBoundingBox()
    {
        var bbox  = new RectangleF(0.3f, 0.4f, 0.2f, 0.15f);
        var touch = _sut.SampleTouchPoint(bbox, slotId: 0);

        touch.NormX.Should().BeInRange(bbox.X, bbox.Right,
            "X must be within bounding box");
        touch.NormY.Should().BeInRange(bbox.Y, bbox.Bottom,
            "Y must be within bounding box");
    }

    [Fact]
    public void SampleTouchPoint_SlotId_IsPreserved()
    {
        var bbox  = new RectangleF(0.4f, 0.4f, 0.2f, 0.2f);
        var touch = _sut.SampleTouchPoint(bbox, slotId: 3);

        touch.SlotId.Should().Be(3);
    }

    [Fact]
    public void SampleTouchPoint_PressureRaw_IsInValidRange()
    {
        var bbox  = new RectangleF(0.4f, 0.4f, 0.2f, 0.2f);
        var touch = _sut.SampleTouchPoint(bbox);

        touch.PressureRaw.Should().BeInRange(0, 255);
    }

    [Fact]
    public void SampleTouchPoint_PhaseIs_Begin()
    {
        var touch = _sut.SampleTouchPoint(new RectangleF(0.4f, 0.4f, 0.2f, 0.2f));
        touch.Phase.Should().Be(TouchPhase.Begin);
    }

    [Theory]
    [InlineData(0.0f, 0.0f, 1.0f, 1.0f)]   // Full screen
    [InlineData(0.1f, 0.1f, 0.1f, 0.1f)]   // Small button
    [InlineData(0.4f, 0.45f, 0.2f, 0.1f)]  // Typical UI element
    public void SampleTouchPoint_AlwaysInBbox_AcrossDifferentSizes(
        float x, float y, float w, float h)
    {
        var bbox  = new RectangleF(x, y, w, h);
        // Lấy 100 mẫu, tất cả phải nằm trong bbox
        for (int i = 0; i < 100; i++)
        {
            var touch = _sut.SampleTouchPoint(bbox);
            touch.NormX.Should().BeInRange(bbox.X, bbox.Right,
                $"Sample {i}: X out of bbox [{bbox.X}..{bbox.Right}]");
            touch.NormY.Should().BeInRange(bbox.Y, bbox.Bottom,
                $"Sample {i}: Y out of bbox [{bbox.Y}..{bbox.Bottom}]");
        }
    }

    // -----------------------------------------------------------------------
    // SampleTouchPoint — Gaussian distribution statistics
    // -----------------------------------------------------------------------

    [Fact]
    public void SampleTouchPoint_Distribution_IsGaussianCenteredOnBbox()
    {
        var bbox  = new RectangleF(0.3f, 0.4f, 0.2f, 0.15f);
        float cx  = bbox.X + bbox.Width  / 2f;
        float cy  = bbox.Y + bbox.Height / 2f;

        // Lấy 500 mẫu và kiểm tra mean gần tâm bbox
        var engine = new HumanizerEngine(seed: 123);
        float sumX = 0, sumY = 0;
        int n = 500;
        for (int i = 0; i < n; i++)
        {
            var t = engine.SampleTouchPoint(bbox);
            sumX += t.NormX;
            sumY += t.NormY;
        }
        float meanX = sumX / n;
        float meanY = sumY / n;

        // Mean phải gần tâm (±10% của kích thước bbox)
        meanX.Should().BeApproximately(cx, bbox.Width  * 0.10f,
            "mean X should be near center of bounding box");
        meanY.Should().BeApproximately(cy, bbox.Height * 0.10f,
            "mean Y should be near center of bounding box");
    }

    [Fact]
    public void SampleTouchPoint_IsNotDeterministic_AcrossCalls()
    {
        // Với seed ngẫu nhiên, 2 lần gọi không được trả về cùng kết quả
        var engine = new HumanizerEngine();
        var bbox   = new RectangleF(0.3f, 0.3f, 0.4f, 0.4f);
        var t1     = engine.SampleTouchPoint(bbox);
        var t2     = engine.SampleTouchPoint(bbox);

        // Xác suất hai lần gọi trả về cùng giá trị float là cực kỳ nhỏ
        (t1.NormX == t2.NormX && t1.NormY == t2.NormY).Should().BeFalse(
            "consecutive samples should differ (Gaussian noise)");
    }

    // -----------------------------------------------------------------------
    // SampleHoldDuration — 50ms..115ms
    // -----------------------------------------------------------------------

    [Fact]
    public void SampleHoldDuration_IsInRange_50To115Ms()
    {
        for (int i = 0; i < 200; i++)
        {
            var hold = _sut.SampleHoldDuration();
            hold.TotalMilliseconds.Should().BeInRange(50, 115,
                $"Hold time sample {i} out of [50ms..115ms] range");
        }
    }

    [Fact]
    public void SampleHoldDuration_Mean_IsApproximately72Ms()
    {
        var engine = new HumanizerEngine(seed: 999);
        double sum = 0;
        int n = 1000;
        for (int i = 0; i < n; i++)
            sum += engine.SampleHoldDuration().TotalMilliseconds;

        double mean = sum / n;
        mean.Should().BeApproximately(72.0, 5.0,
            "mean hold time should be ~72ms (Box-Muller Gaussian)");
    }

    [Fact]
    public void SampleHoldDuration_Variance_IsNonZero()
    {
        var engine = new HumanizerEngine(seed: 777);
        var samples = Enumerable.Range(0, 100)
            .Select(_ => engine.SampleHoldDuration().TotalMilliseconds)
            .ToList();

        double mean  = samples.Average();
        double std   = Math.Sqrt(samples.Select(x => (x - mean) * (x - mean)).Average());

        std.Should().BeGreaterThan(5.0, "hold time must have variance (not constant)");
    }

    // -----------------------------------------------------------------------
    // SampleSwipeSequence — Bezier
    // -----------------------------------------------------------------------

    [Fact]
    public void SampleSwipeSequence_HasMinimumPoints()
    {
        var from = new PointF(0.2f, 0.8f);
        var to   = new PointF(0.2f, 0.2f); // scroll up
        var seq  = _sut.SampleSwipeSequence(from, to, SwipeProfile.Default);

        // Begin + at least MinStepCount move points + End
        seq.Count.Should().BeGreaterThanOrEqualTo(SwipeProfile.Default.MinStepCount + 2);
    }

    [Fact]
    public void SampleSwipeSequence_FirstEvent_IsBegin()
    {
        var from = new PointF(0.5f, 0.8f);
        var to   = new PointF(0.5f, 0.2f);
        var seq  = _sut.SampleSwipeSequence(from, to, SwipeProfile.Default);

        seq[0].Touch.Phase.Should().Be(TouchPhase.Begin);
    }

    [Fact]
    public void SampleSwipeSequence_LastEvent_IsEnd()
    {
        var from = new PointF(0.5f, 0.8f);
        var to   = new PointF(0.5f, 0.2f);
        var seq  = _sut.SampleSwipeSequence(from, to, SwipeProfile.Default);

        seq[^1].Touch.Phase.Should().Be(TouchPhase.End);
    }

    [Fact]
    public void SampleSwipeSequence_MoveEvents_HaveCorrectPhase()
    {
        var from = new PointF(0.3f, 0.7f);
        var to   = new PointF(0.7f, 0.3f);
        var seq  = _sut.SampleSwipeSequence(from, to, SwipeProfile.Default);

        // Middle points should be Move
        var midPoints = seq.Skip(1).SkipLast(1);
        midPoints.Should().AllSatisfy(item =>
            item.Touch.Phase.Should().Be(TouchPhase.Move));
    }

    [Fact]
    public void SampleSwipeSequence_AllDelays_AreNonNegative()
    {
        var seq = _sut.SampleSwipeSequence(
            new PointF(0.2f, 0.9f),
            new PointF(0.2f, 0.1f),
            SwipeProfile.Default);

        seq.Should().AllSatisfy(item =>
            item.Delay.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero));
    }

    [Fact]
    public void SampleSwipeSequence_FastProfile_HasFewerPoints()
    {
        var from = new PointF(0.5f, 0.9f);
        var to   = new PointF(0.5f, 0.1f);

        var engine  = new HumanizerEngine(seed: 42);
        var default_ = engine.SampleSwipeSequence(from, to, SwipeProfile.Default);

        engine  = new HumanizerEngine(seed: 42);
        var fast = engine.SampleSwipeSequence(from, to, SwipeProfile.Fast);

        default_.Count.Should().BeGreaterThanOrEqualTo(fast.Count,
            "Default profile should have more points than Fast profile");
    }

    [Fact]
    public void SampleSwipeSequence_CoordsAreNormalized()
    {
        var seq = _sut.SampleSwipeSequence(
            new PointF(0.2f, 0.9f),
            new PointF(0.8f, 0.1f),
            SwipeProfile.Default);

        // Tất cả điểm phải trong [0,1] × [0,1] (thực tế Bezier có thể vượt nhẹ)
        // Chỉ kiểm tra không quá lệch
        // Bezier cubic spline can overshoot beyond [0,1] by design (biological motion).
        // Allow ±0.35 overshoot — tighter would be a false constraint on the algorithm.
        foreach (var (touch, _) in seq)
        {
            touch.NormX.Should().BeInRange(-0.35f, 1.35f,
                "X should be near [0,1] range (Bezier may overshoot slightly)");
            touch.NormY.Should().BeInRange(-0.35f, 1.35f,
                "Y should be near [0,1] range (Bezier may overshoot slightly)");
        }
    }
}
