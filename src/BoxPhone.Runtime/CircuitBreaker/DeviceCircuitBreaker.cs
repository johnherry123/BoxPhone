// ===========================================================================
// BoxPhone.Runtime.CircuitBreaker — Device Circuit Breaker
// ===========================================================================
namespace BoxPhone.Runtime.CircuitBreaker;

public enum CircuitBreakerState { Closed, Open, HalfOpen }

/// <summary>
/// Circuit Breaker per-device.
/// Closed = bình thường
/// Open   = phát hiện captcha / lỗi → dừng automation, alert operator
/// HalfOpen = thử lại sau thời gian chờ
/// </summary>
public sealed class DeviceCircuitBreaker
{
    private readonly ILogger _log;
    private readonly string  _serial;

    private volatile CircuitBreakerState _state = CircuitBreakerState.Closed;
    private DateTimeOffset               _openedAt;
    private int                          _tripCount;

    private readonly TimeSpan HalfOpenDelay = TimeSpan.FromMinutes(5);

    public CircuitBreakerState State       => _state;
    public int                 TripCount   => _tripCount;

    // Triggered khi circuit trip → tầng trên gửi SignalR alert
    public event Action<string, string>? OnTripped; // (serial, reason)

    public DeviceCircuitBreaker(string serial, ILogger log)
    {
        _serial = serial;
        _log    = log;
    }

    /// <summary>Kích hoạt trip (Open circuit).</summary>
    public void Trip(string reason)
    {
        _state    = CircuitBreakerState.Open;
        _openedAt = DateTimeOffset.UtcNow;
        int count = Interlocked.Increment(ref _tripCount);
        _log.LogWarning("[{S}] Circuit Breaker TRIPPED #{N}. Reason: {R}", _serial, count, reason);
        OnTripped?.Invoke(_serial, reason);
    }

    /// <summary>Reset thủ công bởi operator.</summary>
    public void Reset()
    {
        _state = CircuitBreakerState.Closed;
        _log.LogInformation("[{S}] Circuit Breaker RESET by operator.", _serial);
    }

    /// <summary>Kiểm tra có thể thực thi không (và tự chuyển HalfOpen nếu đủ thời gian).</summary>
    public bool CanExecute()
    {
        if (_state == CircuitBreakerState.Closed) return true;

        if (_state == CircuitBreakerState.Open
         && DateTimeOffset.UtcNow - _openedAt >= HalfOpenDelay)
        {
            _state = CircuitBreakerState.HalfOpen;
            _log.LogInformation("[{S}] Circuit Breaker → HalfOpen (testing).", _serial);
            return true; // Cho phép 1 lần thử
        }

        return false;
    }

    /// <summary>Báo thành công sau HalfOpen → đóng circuit.</summary>
    public void RecordSuccess()
    {
        if (_state == CircuitBreakerState.HalfOpen)
        {
            _state = CircuitBreakerState.Closed;
            _log.LogInformation("[{S}] Circuit Breaker → Closed (HalfOpen test passed).", _serial);
        }
    }
}

