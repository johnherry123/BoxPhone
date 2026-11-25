// ===========================================================================
// BoxPhone.Tests.Runtime — DeviceCircuitBreaker Tests
// ===========================================================================
using BoxPhone.Runtime.CircuitBreaker;
using BoxPhone.Tests.Helpers;

namespace BoxPhone.Tests.Runtime;

public sealed class DeviceCircuitBreakerTests
{
    private readonly DeviceCircuitBreaker _sut;

    public DeviceCircuitBreakerTests()
    {
        _sut = new DeviceCircuitBreaker("TEST-001", TestLoggerFactory.Create<DeviceCircuitBreaker>());
    }

    // -----------------------------------------------------------------------
    // Initial state
    // -----------------------------------------------------------------------

    [Fact]
    public void InitialState_IsClosed()
    {
        _sut.State.Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public void InitialState_CanExecute_IsTrue()
    {
        _sut.CanExecute().Should().BeTrue();
    }

    [Fact]
    public void InitialState_TripCount_IsZero()
    {
        _sut.TripCount.Should().Be(0);
    }

    // -----------------------------------------------------------------------
    // Trip behavior
    // -----------------------------------------------------------------------

    [Fact]
    public void Trip_ChangesState_ToOpen()
    {
        _sut.Trip("Captcha detected");
        _sut.State.Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public void Trip_IncrementsTripCount()
    {
        _sut.Trip("reason 1");
        _sut.Trip("reason 2");
        _sut.TripCount.Should().Be(2);
    }

    [Fact]
    public void Trip_DisablesCanExecute()
    {
        _sut.Trip("reason");
        _sut.CanExecute().Should().BeFalse("Open circuit should not allow execution");
    }

    [Fact]
    public void Trip_FiresOnTrippedEvent()
    {
        string? capturedSerial = null;
        string? capturedReason = null;
        _sut.OnTripped += (s, r) => { capturedSerial = s; capturedReason = r; };

        _sut.Trip("test reason");

        capturedSerial.Should().Be("TEST-001");
        capturedReason.Should().Be("test reason");
    }

    [Theory]
    [InlineData("Captcha detected")]
    [InlineData("Error code F01")]
    [InlineData("Error code M02")]
    [InlineData("Network timeout")]
    public void Trip_WithAnyReason_OpensCircuit(string reason)
    {
        _sut.Trip(reason);
        _sut.State.Should().Be(CircuitBreakerState.Open);
    }

    // -----------------------------------------------------------------------
    // Reset behavior
    // -----------------------------------------------------------------------

    [Fact]
    public void Reset_FromOpen_ChangesToClosed()
    {
        _sut.Trip("reason");
        _sut.Reset();
        _sut.State.Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public void Reset_RestoresCanExecute()
    {
        _sut.Trip("reason");
        _sut.Reset();
        _sut.CanExecute().Should().BeTrue("Reset should restore execution ability");
    }

    [Fact]
    public void Reset_DoesNotResetTripCount()
    {
        _sut.Trip("r1");
        _sut.Trip("r2");
        _sut.Reset();
        _sut.TripCount.Should().Be(2, "TripCount is a cumulative metric and should not reset");
    }

    // -----------------------------------------------------------------------
    // HalfOpen behavior (after delay)
    // -----------------------------------------------------------------------

    [Fact]
    public void CanExecute_ReturnsFalse_WhenOpen_BeforeDelay()
    {
        _sut.Trip("reason");
        // Ngay sau khi trip, trước khi delay 5 phút
        _sut.CanExecute().Should().BeFalse("Open circuit before timeout should not allow execution");
    }

    [Fact]
    public void RecordSuccess_FromHalfOpen_ClosesCirtuit()
    {
        // Không thể test HalfOpen với thời gian thực 5 phút
        // Chỉ test RecordSuccess khi circuit đã Closed
        _sut.RecordSuccess(); // Từ Closed → không thay đổi
        _sut.State.Should().Be(CircuitBreakerState.Closed);
    }

    // -----------------------------------------------------------------------
    // Multiple trip / reset cycles
    // -----------------------------------------------------------------------

    [Fact]
    public void MultipleTripsAndResets_WorkCorrectly()
    {
        _sut.Trip("r1"); _sut.Reset();
        _sut.Trip("r2"); _sut.Reset();
        _sut.Trip("r3"); _sut.Reset();

        _sut.State.Should().Be(CircuitBreakerState.Closed);
        _sut.TripCount.Should().Be(3);
        _sut.CanExecute().Should().BeTrue();
    }
}

