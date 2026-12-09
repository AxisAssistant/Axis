namespace Axis.Core.Contracts;

public enum BackgroundTaskStatus
{
    Pending,
    Running,
    Paused,
    WaitingApproval,
    Completed,
    Failed,
    Cancelled
}

public static class BackgroundTaskStatusExtensions
{
    public static bool IsTerminal(this BackgroundTaskStatus status) =>
        status is BackgroundTaskStatus.Completed or BackgroundTaskStatus.Failed or BackgroundTaskStatus.Cancelled;

    public static bool IsActive(this BackgroundTaskStatus status) =>
        status is BackgroundTaskStatus.Pending or BackgroundTaskStatus.Running or BackgroundTaskStatus.WaitingApproval;
}

public sealed record PendingTaskApproval(
    string ToolName,
    string ArgumentsJson,
    string Reason,
    DateTimeOffset RequestedUtc);

public sealed record BackgroundTaskRecord(
    long Id,
    string Title,
    string Prompt,
    BackgroundTaskStatus Status,
    string? ProgressMessage,
    string? Result,
    string? ErrorMessage,
    string? CheckpointJson,
    PendingTaskApproval? PendingApproval,
    long? RecurringTaskId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    bool NotificationPending = false,
    bool PausedByUser = false);

public enum RecurringScheduleKind
{
    Interval,
    Daily
}

public sealed record RecurringTaskRecord(
    long Id,
    string Title,
    string Prompt,
    RecurringScheduleKind ScheduleKind,
    int? IntervalSeconds,
    string? DailyTime,
    bool Enabled,
    DateTimeOffset NextRunUtc,
    DateTimeOffset? LastRunUtc,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

public enum TaskNotificationKind
{
    ApprovalRequired,
    Completed,
    Failed,
    Cancelled
}

public sealed record TaskNotification(
    long TaskId,
    string TaskTitle,
    TaskNotificationKind Kind,
    string Message,
    PendingTaskApproval? PendingApproval = null,
    DateTimeOffset? TimestampUtc = null);

public interface ITaskNotifier
{
    Task NotifyAsync(TaskNotification notification, CancellationToken cancellationToken);
}

public sealed record TaskActionResult(bool Succeeded, string Message, BackgroundTaskRecord? Task = null)
{
    public static TaskActionResult Ok(string message, BackgroundTaskRecord? task = null) => new(true, message, task);
    public static TaskActionResult Rejected(string message, BackgroundTaskRecord? task = null) => new(false, message, task);
}

public interface ITaskStore
{
    BackgroundTaskRecord CreateTask(
        string title,
        string prompt,
        long? recurringTaskId = null,
        DateTimeOffset? nowUtc = null);

    BackgroundTaskRecord? GetTask(long id);

    IReadOnlyList<BackgroundTaskRecord> ListTasks(int limit = 100);

    bool UpdateTaskState(
        long id,
        BackgroundTaskStatus status,
        string? progressMessage = null,
        string? result = null,
        string? errorMessage = null,
        string? checkpointJson = null,
        bool preserveCheckpoint = true,
        PendingTaskApproval? pendingApproval = null,
        bool clearPendingApproval = false,
        bool setStartedUtc = false,
        bool setCompletedUtc = false,
        DateTimeOffset? nowUtc = null,
        bool allowFromFailed = false,
        bool clearErrorMessage = false,
        bool clearCompletedUtc = false,
        bool? notificationPending = null,
        bool pausedByUser = false);

    bool UpdateTaskProgress(
        long id,
        string progressMessage,
        string? checkpointJson = null,
        DateTimeOffset? nowUtc = null);

    int RecoverInterruptedTasks(DateTimeOffset? nowUtc = null);

    /// <summary>
    /// True when a run of the schedule is still in progress (pending, running or waiting for approval) or was
    /// paused by the user. Either one means a new run of the same schedule must not start yet.
    /// </summary>
    bool HasBlockingTaskForSchedule(long recurringTaskId);

    /// <summary>
    /// Cancels earlier runs of the schedule that a shutdown or restart left Paused, now that
    /// <paramref name="newTaskId"/> has replaced them. Runs the user paused are never touched.
    /// Returns the cancelled runs.
    /// </summary>
    IReadOnlyList<BackgroundTaskRecord> SupersedeInterruptedTasksForSchedule(
        long recurringTaskId,
        long newTaskId,
        DateTimeOffset? nowUtc = null);

    IReadOnlyList<BackgroundTaskRecord> ConsumePendingNotifications(DateTimeOffset? nowUtc = null);

    bool MarkNotificationDelivered(long id, DateTimeOffset? nowUtc = null);

    bool DeleteTask(long id);

    RecurringTaskRecord CreateRecurringTask(
        string title,
        string prompt,
        RecurringScheduleKind scheduleKind,
        int? intervalSeconds,
        string? dailyTime,
        DateTimeOffset nextRunUtc,
        DateTimeOffset? nowUtc = null);

    RecurringTaskRecord? GetRecurringTask(long id);

    IReadOnlyList<RecurringTaskRecord> ListRecurringTasks(int limit = 100);

    IReadOnlyList<RecurringTaskRecord> GetDueRecurringTasks(DateTimeOffset nowUtc);

    bool UpdateRecurringTaskSchedule(
        long id,
        DateTimeOffset nextRunUtc,
        DateTimeOffset? lastRunUtc,
        DateTimeOffset? nowUtc = null);

    bool SetRecurringTaskEnabled(
        long id,
        bool enabled,
        DateTimeOffset? nextRunUtc = null,
        DateTimeOffset? nowUtc = null);

    bool DeleteRecurringTask(long id);
}
