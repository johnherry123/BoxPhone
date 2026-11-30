namespace BoxPhone.Shared.Models;

/// <summary>Sự kiện chạm phần cứng (đa điểm).</summary>
public sealed record HardwareTouch(
    int        SlotId,       // Multi-touch slot [0..9]
    float      NormX,        // [0.0 .. 1.0]
    float      NormY,        // [0.0 .. 1.0]
    int        PressureRaw,  // [0 .. 255]
    TouchPhase Phase
);

/// <summary>Sự kiện bàn phím phần cứng.</summary>
public sealed record HardwareKey(
    AndroidKeyCode KeyCode,
    KeyAction      Action,
    int            RepeatCount = 0
);

public enum TouchPhase  { Begin, Move, End }

public enum KeyAction   { Down, Up }

/// <summary>Keycode Android quan trọng.</summary>
public enum AndroidKeyCode : int
{
    Back   = 4,
    Home   = 3,
    Menu   = 82,
    Power  = 26,
    Enter  = 66,
    Delete = 67
}
