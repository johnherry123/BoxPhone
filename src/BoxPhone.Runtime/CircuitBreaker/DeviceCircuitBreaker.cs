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
    private readonly ILogger  _log;
    private readonly string   _serial;
    private readonly Lock     _lock = new();
    private readonly TimeSpan _halfOpenDelay;

    private CircuitBreakerState _state = CircuitBreakerState.Closed;
    private DateTimeOffset      _openedAt;
    private int                 _tripCount;

    public CircuitBreakerState State
    {
        get { lock (_lock) return _state; }
    }

    public int TripCount
    {
        get { lock (_lock) return _tripCount; }
    }

    // Triggered khi circuit trip → tầng trên gửi SignalR alert
    public event Action<string, string>? OnTripped; // (serial, reason)

    public DeviceCircuitBreaker(string serial, ILogger log, TimeSpan? halfOpenDelay = null)
    {
        _serial        = serial;
        _log           = log;
        _halfOpenDelay = halfOpenDelay ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>Kích hoạt trip (Open circuit).</summary>
    public void Trip(string reason)
    {
        int count;
        lock (_lock)
        {
            _state    = CircuitBreakerState.Open;
            _openedAt = DateTimeOffset.UtcNow;
            count     = ++_tripCount;
        }
        _log.LogWarning("[{S}] Circuit Breaker TRIPPED #{N}. Reason: {R}", _serial, count, reason);
        OnTripped?.Invoke(_serial, reason);
    }

    /// <summary>Reset thủ công bởi operator (TripCount là metric cộng dồn, giữ nguyên).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _state = CircuitBreakerState.Closed;
        }
        _log.LogInformation("[{S}] Circuit Breaker RESET by operator.", _serial);
    }

    /// <summary>Kiểm tra có thể thực thi không (và tự chuyển HalfOpen nếu đủ thời gian).</summary>
    public bool CanExecute()
    {
        bool transitionedToHalfOpen = false;
        bool allowed;

        lock (_lock)
        {
            if (_state == CircuitBreakerState.Closed)
            {
                allowed = true;
            }
            else if (_state == CircuitBreakerState.Open
                  && DateTimeOffset.UtcNow - _openedAt >= _halfOpenDelay)
            {
                _state               = CircuitBreakerState.HalfOpen;
                transitionedToHalfOpen = true;
                allowed              = true;
            }
            else
            {
                allowed = _state == CircuitBreakerState.HalfOpen;
            }
        }

        if (transitionedToHalfOpen)
            _log.LogInformation("[{S}] Circuit Breaker → HalfOpen (testing).", _serial);

        return allowed;
    }

    /// <summary>Báo thành công sau HalfOpen → đóng circuit.</summary>
    public void RecordSuccess()
    {
        bool closed = false;
        lock (_lock)
        {
            if (_state == CircuitBreakerState.HalfOpen)
            {
                _state = CircuitBreakerState.Closed;
                closed = true;
            }
        }
        if (closed)
            _log.LogInformation("[{S}] Circuit Breaker → Closed (HalfOpen test passed).", _serial);
    }

    /// <summary>
    /// Báo thất bại khi đang ở trạng thái HalfOpen → mở lại circuit ngay lập tức,
    /// tránh kẹt vĩnh viễn ở HalfOpen.
    /// </summary>
    public void RecordFailure(string? reason = null)
    {
        int count;
        bool reopened = false;
        lock (_lock)
        {
            if (_state == CircuitBreakerState.HalfOpen)
            {
                _state    = CircuitBreakerState.Open;
                _openedAt = DateTimeOffset.UtcNow;
                count     = ++_tripCount;
                reopened  = true;
            }
            else
            {
                return;
            }
        }

        if (reopened)
        {
            string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "HalfOpen probe failed" : reason;
            _log.LogWarning("[{S}] Circuit Breaker HalfOpen probe FAILED #{N} → Open. Reason: {R}",
                _serial, count, effectiveReason);
            OnTripped?.Invoke(_serial, effectiveReason);
        }
    }
}

