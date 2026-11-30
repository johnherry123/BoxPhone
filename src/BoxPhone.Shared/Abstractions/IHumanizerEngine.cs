using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>Engine sinh tọa độ và quỹ đạo chạm mô phỏng sinh học.</summary>
public interface IHumanizerEngine
{
    HardwareTouch SampleTouchPoint(RectangleF boundingBox, int slotId = 0);
    IReadOnlyList<(HardwareTouch Touch, TimeSpan Delay)> SampleSwipeSequence(
        PointF from, PointF to, SwipeProfile profile);
    TimeSpan SampleHoldDuration();
}
