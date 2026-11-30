namespace BoxPhone.Runtime.Workflow;

public interface IWorkflowRunner
{
    /// <param name="startAtStep">First step to execute (0 = beginning).</param>
    /// <param name="resumed">True when re-starting after an interruption (IP rotation).</param>
    /// <param name="onStep">Called with the index of every step as it starts (and with Steps.Count at the end).</param>
    Task<WorkflowRunResult> RunAsync(
        string serial, string workflowJson, int startAtStep, bool resumed,
        Action<int>? onStep, CancellationToken ct);
}
