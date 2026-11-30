namespace BoxPhone.Runtime.Workflow;

public sealed record WorkflowRunResult(bool Success, int StepsCompleted, int FailedStep, string? Error)
{
    public static WorkflowRunResult Ok(int steps) => new(true, steps, -1, null);
    public static WorkflowRunResult Fail(int step, string error, int done) => new(false, done, step, error);
}
