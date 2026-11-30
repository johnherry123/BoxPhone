using BoxPhone.Shared.Models;

namespace BoxPhone.Shared.Abstractions;

/// <summary>Discriminated union tất cả message gửi vào mailbox Actor.</summary>
public abstract record ActorMessage
{
    public sealed record StartWorkflow(string WorkflowId, string WorkflowJson) : ActorMessage;
    public sealed record StopWorkflow  : ActorMessage;
    /// <summary>Posted by the actor's own workflow runner when a run ends (success, failure or step error).</summary>
    public sealed record WorkflowFinished(string WorkflowId, bool Success, string? Error, int FailedStep) : ActorMessage;
    public sealed record TriggerIpRotation : ActorMessage;
    public sealed record ResetCircuitBreaker : ActorMessage;
    public sealed record InjectManualTouch(HardwareTouch Touch) : ActorMessage;
    public sealed record InjectManualKey(HardwareKey Key) : ActorMessage;
    public sealed record Shutdown : ActorMessage;
}
