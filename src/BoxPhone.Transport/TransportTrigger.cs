namespace BoxPhone.Transport;

// ── Trigger enum for the state machine ──────────────────────────────────────

internal enum TransportTrigger
{
    Connect,
    AdbOk,
    ReversePortOk,
    ScrcpyOk,
    ReadLoopStarted,
    Disconnect,
    Fault
}
