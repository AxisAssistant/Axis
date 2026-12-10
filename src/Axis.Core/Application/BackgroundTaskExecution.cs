using Axis.Core.Contracts;

namespace Axis.Core.Application;

public sealed class BackgroundTaskExecutionContext(
    BackgroundTaskRecord task,
    IExecutionGateway executionGateway,
    Action<string, string?> reportProgress,
    IReadOnlyList<ITool>? tools = null)
{
    public BackgroundTaskRecord Task { get; } = task ?? throw new ArgumentNullException(nameof(task));
    public IExecutionGateway ExecutionGateway { get; } = executionGateway ?? throw new ArgumentNullException(nameof(executionGateway));
    public IReadOnlyList<ITool>? Tools { get; } = tools;

    /// <summary>
    /// True when the task result was composed deterministically from tool results (e.g. weather or news)
    /// and must not be reworded by a completion summary model.
    /// </summary>
    public bool IsGroundedResult { get; private set; }

    public void MarkGroundedResult() => IsGroundedResult = true;

    public void ReportProgress(string progressMessage, string? checkpointJson = null) =>
        reportProgress(progressMessage, checkpointJson);
}

/// <summary>
/// What a task's tools are built from. <see cref="BudgetApproval"/> asks the user through the task's own approval,
/// so a tool that calls an external AI over the budget puts the task into WaitingApproval instead of going ahead.
/// </summary>
public sealed record BackgroundTaskToolContext(BackgroundTaskRecord Task, IBudgetApproval BudgetApproval);

public sealed class BackgroundTaskToolFailureException(string toolName, string? errorCode, string detail)
    : Exception($"{toolName} failed: {detail}")
{
    public string ToolName { get; } = toolName;
    public string? ErrorCode { get; } = errorCode;
    public string Detail { get; } = detail;
}

public interface IBackgroundTaskRunner
{
    Task<string> RunAsync(BackgroundTaskExecutionContext context, CancellationToken cancellationToken);
}

public sealed class NullTaskNotifier : ITaskNotifier
{
    public static NullTaskNotifier Instance { get; } = new();
    public Task NotifyAsync(TaskNotification notification, CancellationToken cancellationToken) => Task.CompletedTask;
}
