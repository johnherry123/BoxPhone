// ===========================================================================
// BoxPhone.Transport.Commands - ClockCommands
// The tunnel rejects every UDP packet except DNS (which also kills NTP, UDP 123). A phone without
// SIM/NITZ then drifts and eventually fails TLS checks. The PC clock is pushed instead:
// `cmd alarm set-time` works for the adb shell user without root.
// ===========================================================================
namespace BoxPhone.Transport.Commands;

public static class ClockCommands
{
    public static string SetTime(DateTimeOffset nowUtc)
        => $"cmd alarm set-time {nowUtc.ToUnixTimeMilliseconds()}";
}
