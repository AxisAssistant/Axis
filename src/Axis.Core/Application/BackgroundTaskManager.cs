using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Models;

namespace Axis.Core.Application;

/// <summary>
/// Manages durable background tasks: execution outside the interactive turn, pause/resume with checkpoints,
/// cancellation, approval gating via <see cref="ExecutionGateway"/>, and notifications.
/// </summary>
public sealed class BackgroundTaskManager : IAsyncDisposable
{
    private static readonly TimeSpan CompletionSummaryTimeout = TimeSpan.FromSeconds(15);
    private readonly ITaskStore _store;
    private readonly IToolRegistry _toolRegistry;
    private readonly Func<BackgroundTaskToolContext, IReadOnlyList<ITool>>? _taskToolFactory;
    private readonly IPermissionPolicy _permissionPolicy;
    private readonly IBackgroundTaskRunner _runner;
    private readonly ITaskNotifier _notifier;
    private readonly ILocalModel? _completionSummaryModel;
    private readonly string? _summaryReasoningEffort;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<long, ActiveRun> _activeRuns = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private bool _disposed;

    public BackgroundTaskManager(
        ITaskStore store,
        IToolRegistry toolRegistry,
        IPermissionPolicy permissionPolicy,
        IBackgroundTaskRunner runner,
        ITaskNotifier? notifier = null,
        ILocalModel? completionSummaryModel = null,
        string? summaryReasoningEffort = null,
        TimeProvider? timeProvider = null,
        Func<BackgroundTaskToolContext, IReadOnlyList<ITool>>? taskToolFactory = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _permissionPolicy = permissionPolicy ?? throw new ArgumentNullException(nameof(permissionPolicy));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _notifier = notifier ?? NullTaskNotifier.Instance;
        _completionSummaryModel = completionSummaryModel;
        _summaryReasoningEffort = summaryReasoningEffort;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _taskToolFactory = taskToolFactory;
    }

    public int RecoverInterruptedTasks() =>
        _store.RecoverInterruptedTasks(_timeProvider.GetUtcNow());

    public IReadOnlyList<BackgroundTaskRecord> ConsumePendingNotifications() =>
        _store.ConsumePendingNotifications(_timeProvider.GetUtcNow());

    public TaskActionResult DeleteTask(long id)
    {
        lock (_gate)
        {
            var task = _store.GetTask(id);
            if (task is null)
                return TaskActionResult.Rejected($"Task #{id} was not found.");
            if (!task.Status.IsTerminal() || _activeRuns.ContainsKey(id))
                return TaskActionResult.Rejected(
                    $"Task #{id} cannot be deleted while its status is {task.Status}. Cancel it first.",
                    task);
            return _store.DeleteTask(id)
                ? TaskActionResult.Ok($"Deleted task #{id}.")
                : TaskActionResult.Rejected($"Task #{id} could not be deleted.", task);
        }
    }

    public BackgroundTaskRecord StartTask(string prompt, string? title = null, long? recurringTaskId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var normalizedPrompt = prompt.Trim();
        var normalizedTitle = NormalizeTitle(title, normalizedPrompt);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var record = _store.CreateTask(normalizedTitle, normalizedPrompt, recurringTaskId, _timeProvider.GetUtcNow());
            LaunchRunLocked(record.Id);
            return record;
        }
    }

    public BackgroundTaskRecord? GetTask(long id) => _store.GetTask(id);

    public IReadOnlyList<BackgroundTaskRecord> ListTasks(int limit = 100) => _store.ListTasks(limit);

    public async Task<TaskActionResult> PauseTaskAsync(long id)
    {
        ActiveRun? runToAwait = null;
        lock (_gate)
        {
            var task = _store.GetTask(id);
            if (task is null)
                return TaskActionResult.Rejected($"Task #{id} was not found.");
            if (task.Status == BackgroundTaskStatus.WaitingApproval)
                return TaskActionResult.Rejected(
                    $"Task #{id} is waiting for approval. Respond with /task approve {id}, /task deny {id}, or /task cancel {id}.",
                    task);
            if (task.Status == BackgroundTaskStatus.Paused)
                return TaskActionResult.Rejected($"Task #{id} is already paused.", task);
            if (task.Status.IsTerminal())
                return TaskActionResult.Rejected($"Task #{id} is already {task.Status}.", task);

            if (_activeRuns.TryGetValue(id, out var run))
            {
                run.PauseRequested = true;
                runToAwait = run;
                try
                {
                    run.Cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            else
            {
                MarkPaused(id, byUser: true);
            }
        }

        if (runToAwait is not null)
            await AwaitWorkerQuietlyAsync(runToAwait.WorkerTask).ConfigureAwait(false);

        var updated = _store.GetTask(id);
        return updated?.Status == BackgroundTaskStatus.Paused
            ? TaskActionResult.Ok($"Paused task #{id}.", updated)
            : TaskActionResult.Rejected($"Task #{id} could not be paused (current status: {updated?.Status}).", updated);
    }

    public TaskActionResult ResumeTask(long id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var task = _store.GetTask(id);
            if (task is null)
                return TaskActionResult.Rejected($"Task #{id} was not found.");
            if (task.Status == BackgroundTaskStatus.WaitingApproval)
                return TaskActionResult.Rejected(
                    $"Task #{id} is waiting for approval and cannot be resumed directly. Use /task approve {id}, /task deny {id}, or /task cancel {id}.",
                    task);
            if (task.Status != BackgroundTaskStatus.Paused && task.Status != BackgroundTaskStatus.Failed)
                return TaskActionResult.Rejected(
                    $"Task #{id} cannot be resumed because its status is {task.Status}.",
                    task);
            if (_activeRuns.ContainsKey(id))
                return TaskActionResult.Rejected($"Task #{id} is already running.", task);

            var updatedOk = _store.UpdateTaskState(
                id,
                BackgroundTaskStatus.Pending,
                progressMessage: task.Status == BackgroundTaskStatus.Failed ? "Retrying from checkpoint..." : "Resuming...",
                clearPendingApproval: true,
                nowUtc: _timeProvider.GetUtcNow(),
                allowFromFailed: true,
                clearErrorMessage: true,
                clearCompletedUtc: true,
                notificationPending: false);
            if (!updatedOk)
                return TaskActionResult.Rejected($"Task #{id} could not be resumed.", _store.GetTask(id));

            LaunchRunLocked(id);
            return TaskActionResult.Ok($"Resumed task #{id}.", _store.GetTask(id));
        }
    }

    public async Task<TaskActionResult> CancelTaskAsync(long id)
    {
        ActiveRun? runToAwait = null;
        BackgroundTaskRecord? taskBefore;
        lock (_gate)
        {
            taskBefore = _store.GetTask(id);
            if (taskBefore is null)
                return TaskActionResult.Rejected($"Task #{id} was not found.");
            if (taskBefore.Status.IsTerminal())
                return TaskActionResult.Rejected($"Task #{id} is already {taskBefore.Status}.", taskBefore);

            if (_activeRuns.TryGetValue(id, out var run))
            {
                run.CancelRequested = true;
                runToAwait = run;
                run.PendingApprovalCompletion?.TrySetCanceled();
                try
                {
                    run.Cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _store.UpdateTaskState(
                id,
                BackgroundTaskStatus.Cancelled,
                progressMessage: "Cancelled by user.",
                checkpointJson: null,
                preserveCheckpoint: false,
                clearPendingApproval: true,
                setCompletedUtc: true,
                nowUtc: _timeProvider.GetUtcNow(),
                notificationPending: false);
        }

        if (runToAwait is not null)
            await AwaitWorkerQuietlyAsync(runToAwait.WorkerTask).ConfigureAwait(false);

        // The worker may have finished in the moment before the cancel was recorded; a finished task keeps its
        // real status, so report that instead of claiming it was cancelled.
        var updated = _store.GetTask(id);
        if (updated is null)
            return TaskActionResult.Rejected($"Task #{id} was not found.");
        return updated.Status == BackgroundTaskStatus.Cancelled
            ? TaskActionResult.Ok($"Cancelled task #{id}.", updated)
            : TaskActionResult.Rejected(
                $"Task #{id} finished before it could be cancelled (current status: {updated.Status}).",
                updated);
    }

    /// <summary>
    /// Cancels earlier runs of a schedule that a shutdown or restart left Paused, once <paramref name="newTaskId"/>
    /// has started in their place, and tells the user about each one. Runs the user paused are left alone.
    /// </summary>
    public IReadOnlyList<BackgroundTaskRecord> SupersedeInterruptedScheduleRuns(long recurringTaskId, long newTaskId)
    {
        IReadOnlyList<BackgroundTaskRecord> superseded;
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            superseded = _store.SupersedeInterruptedTasksForSchedule(recurringTaskId, newTaskId, now);
        }

        foreach (var task in superseded)
        {
            _ = NotifySafelyAsync(new TaskNotification(
                task.Id,
                task.Title,
                TaskNotificationKind.Cancelled,
                TaskNotificationFormatter.FormatSuperseded(task.Id, task.Title, newTaskId),
                TimestampUtc: now));
        }
        return superseded;
    }

    public TaskActionResult RespondToApproval(long id, bool approved)
    {
        TaskCompletionSource<bool>? completion;
        BackgroundTaskRecord? updated;
        lock (_gate)
        {
            var task = _store.GetTask(id);
            if (task is null)
                return TaskActionResult.Rejected($"Task #{id} was not found.");
            if (task.Status != BackgroundTaskStatus.WaitingApproval ||
                !_activeRuns.TryGetValue(id, out var run) ||
                run.PendingApprovalCompletion is null)
            {
                return TaskActionResult.Rejected($"Task #{id} is not waiting for approval.", task);
            }

            completion = run.PendingApprovalCompletion;
            run.PendingApprovalCompletion = null;
            run.PendingApproval = null;
            _store.UpdateTaskState(
                id,
                BackgroundTaskStatus.Running,
                progressMessage: approved ? "Approval granted; continuing..." : "Approval denied; continuing...",
                clearPendingApproval: true,
                nowUtc: _timeProvider.GetUtcNow());
            updated = _store.GetTask(id);
        }

        completion.TrySetResult(approved);
        return TaskActionResult.Ok(
            approved ? $"Approved pending action for task #{id}." : $"Denied pending action for task #{id}.",
            updated);
    }

    /// <summary>Waits until a specific task has no active background worker (useful in tests and shutdown).</summary>
    public async Task WaitForTaskIdleAsync(long id, CancellationToken cancellationToken = default)
    {
        Task? worker;
        lock (_gate)
        {
            worker = _activeRuns.TryGetValue(id, out var run) ? run.WorkerTask : null;
        }
        if (worker is not null)
            await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Task[] activeWorkers;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _shutdownCts.Cancel();
            var workers = new List<Task>(_activeRuns.Count);
            foreach (var run in _activeRuns.Values)
            {
                run.ShutdownRequested = true;
                run.PendingApprovalCompletion?.TrySetCanceled();
                try
                {
                    run.Cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                workers.Add(run.WorkerTask);
            }
            activeWorkers = workers.ToArray();
        }

        foreach (var worker in activeWorkers)
            await AwaitWorkerQuietlyAsync(worker).ConfigureAwait(false);
        _shutdownCts.Dispose();
    }

    private void LaunchRunLocked(long taskId)
    {
        var run = new ActiveRun(taskId);
        _activeRuns[taskId] = run;
        run.WorkerTask = Task.Run(() => RunTaskAsync(taskId, run));
    }

    private async Task RunTaskAsync(long taskId, ActiveRun run)
    {
        try
        {
            lock (_gate)
            {
                if (run.CancelRequested)
                    return;
                if (run.PauseRequested || run.ShutdownRequested)
                {
                    MarkPaused(taskId, byUser: run.PauseRequested);
                    return;
                }
            }

            if (!_store.UpdateTaskState(
                    taskId,
                    BackgroundTaskStatus.Running,
                    progressMessage: "Running...",
                    clearPendingApproval: true,
                    setStartedUtc: true,
                    nowUtc: _timeProvider.GetUtcNow()))
            {
                return;
            }

            var currentRecord = _store.GetTask(taskId);
            if (currentRecord is null || currentRecord.Status.IsTerminal())
                return;

            var approval = new TaskScopedApproval(this, taskId, currentRecord.Title, run);
            IReadOnlyList<ITool>? scopedTools = null;
            var activeRegistry = _toolRegistry;
            if (_taskToolFactory is not null)
            {
                // Budget confirmations from this task's tools go through the same approval as its tool confirmations,
                // so they stop the task in WaitingApproval too.
                scopedTools = _taskToolFactory(new BackgroundTaskToolContext(currentRecord, new BudgetApprovalPrompt(approval)));
                activeRegistry = new Infrastructure.ToolRegistry(scopedTools);
            }
            var gateway = new ExecutionGateway(activeRegistry, _permissionPolicy, approval);
            var context = new BackgroundTaskExecutionContext(
                currentRecord,
                gateway,
                (progress, checkpoint) =>
                {
                    lock (_gate)
                    {
                        if (run.CancelRequested)
                            return;
                    }
                    _store.UpdateTaskProgress(taskId, progress, checkpoint, _timeProvider.GetUtcNow());
                },
                scopedTools);

            var output = await _runner.RunAsync(context, run.Cancellation.Token).ConfigureAwait(false);

            bool shouldComplete;
            bool shouldPause;
            bool pausedByUser;
            lock (_gate)
            {
                shouldComplete = !run.CancelRequested && !run.PauseRequested && !run.ShutdownRequested;
                shouldPause = !run.CancelRequested && (run.PauseRequested || run.ShutdownRequested);
                pausedByUser = run.PauseRequested;
            }

            if (shouldPause)
            {
                MarkPaused(taskId, pausedByUser);
                return;
            }

            if (!shouldComplete)
                return;

            if (!_store.UpdateTaskState(
                    taskId,
                    BackgroundTaskStatus.Completed,
                    progressMessage: "Completed.",
                    result: output,
                    checkpointJson: null,
                    preserveCheckpoint: false,
                    clearPendingApproval: true,
                    setCompletedUtc: true,
                    nowUtc: _timeProvider.GetUtcNow(),
                    notificationPending: true))
            {
                return;
            }

            if (_shutdownCts.IsCancellationRequested)
                return;

            var completedTask = _store.GetTask(taskId) ?? currentRecord;
            string message;
            using (var summaryCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token))
            {
                summaryCts.CancelAfter(CompletionSummaryTimeout);
                try
                {
                    message = await TaskNotificationFormatter.FormatCompletedAsync(
                        completedTask,
                        output,
                        _completionSummaryModel,
                        _summaryReasoningEffort,
                        summaryCts.Token,
                        bypassSummary: context.IsGroundedResult).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    message = await TaskNotificationFormatter.FormatCompletedAsync(
                        completedTask,
                        output,
                        summaryModel: null,
                        _summaryReasoningEffort,
                        CancellationToken.None,
                        bypassSummary: true).ConfigureAwait(false);
                }
            }

            if (_shutdownCts.IsCancellationRequested)
                return;

            var delivered = await NotifySafelyAsync(new TaskNotification(
                taskId,
                completedTask.Title,
                TaskNotificationKind.Completed,
                message,
                TimestampUtc: _timeProvider.GetUtcNow())).ConfigureAwait(false);
            if (delivered)
                _store.MarkNotificationDelivered(taskId, _timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException)
        {
            bool cancelRequested;
            bool pauseRequested;
            bool shutdownRequested;
            lock (_gate)
            {
                cancelRequested = run.CancelRequested;
                pauseRequested = run.PauseRequested;
                shutdownRequested = run.ShutdownRequested;
            }

            if (cancelRequested)
            {
                _store.UpdateTaskState(
                    taskId,
                    BackgroundTaskStatus.Cancelled,
                    progressMessage: "Cancelled by user.",
                    checkpointJson: null,
                    preserveCheckpoint: false,
                    clearPendingApproval: true,
                    setCompletedUtc: true,
                    nowUtc: _timeProvider.GetUtcNow(),
                    notificationPending: false);
            }
            else if (pauseRequested || shutdownRequested)
            {
                MarkPaused(taskId, byUser: pauseRequested);
            }
            else
            {
                await FailTaskAsync(taskId, "The task timed out or was cancelled unexpectedly.").ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            bool cancelRequested;
            lock (_gate)
            {
                cancelRequested = run.CancelRequested;
            }
            if (!cancelRequested)
                await FailTaskAsync(taskId, exception.Message).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_activeRuns.TryGetValue(taskId, out var current) && ReferenceEquals(current, run))
                    _activeRuns.Remove(taskId);
            }
            run.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// Records a pause and who asked for it. A pause the user asked for wins over a shutdown that arrives while
    /// it is taking effect: a scheduled run the user paused is kept until they resume or cancel it, while a run
    /// that was only interrupted by a shutdown may be replaced by the schedule's next run.
    /// </summary>
    private void MarkPaused(long taskId, bool byUser)
    {
        string message;
        if (!byUser)
        {
            message = "Paused on Axis shutdown. Use /task resume <id> to continue.";
        }
        else
        {
            var scheduleId = _store.GetTask(taskId)?.RecurringTaskId;
            message = scheduleId.HasValue
                ? $"Paused by user. Schedule #{scheduleId.Value} starts no new runs until this task is resumed or cancelled."
                : "Paused by user.";
        }

        _store.UpdateTaskState(
            taskId,
            BackgroundTaskStatus.Paused,
            progressMessage: message,
            clearPendingApproval: true,
            nowUtc: _timeProvider.GetUtcNow(),
            pausedByUser: byUser);
    }

    private async Task FailTaskAsync(long taskId, string errorMessage)
    {
        if (!_store.UpdateTaskState(
                taskId,
                BackgroundTaskStatus.Failed,
                progressMessage: "Failed. Use /task resume <id> to retry from checkpoint.",
                errorMessage: errorMessage,
                preserveCheckpoint: true,
                clearPendingApproval: true,
                setCompletedUtc: true,
                nowUtc: _timeProvider.GetUtcNow(),
                notificationPending: true))
        {
            return;
        }

        if (_shutdownCts.IsCancellationRequested)
            return;

        var task = _store.GetTask(taskId);
        var title = task?.Title ?? $"Task #{taskId}";
        var delivered = await NotifySafelyAsync(new TaskNotification(
            taskId,
            title,
            TaskNotificationKind.Failed,
            TaskNotificationFormatter.FormatFailed(taskId, title, errorMessage),
            TimestampUtc: _timeProvider.GetUtcNow())).ConfigureAwait(false);
        if (delivered)
            _store.MarkNotificationDelivered(taskId, _timeProvider.GetUtcNow());
    }

    private async Task<bool> RequestApprovalAsync(
        long taskId,
        string taskTitle,
        ActiveRun run,
        ToolDefinition tool,
        JsonElement arguments,
        string reason,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = new PendingTaskApproval(
            tool.Name,
            arguments.GetRawText(),
            reason,
            _timeProvider.GetUtcNow());
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            if (run.CancelRequested || run.PauseRequested || run.ShutdownRequested || cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            run.PendingApproval = pending;
            run.PendingApprovalCompletion = tcs;
            var updated = _store.UpdateTaskState(
                taskId,
                BackgroundTaskStatus.WaitingApproval,
                progressMessage: $"Waiting for user approval: {tool.Name}",
                pendingApproval: pending,
                nowUtc: _timeProvider.GetUtcNow());
            if (!updated)
            {
                run.PendingApproval = null;
                run.PendingApprovalCompletion = null;
                throw new OperationCanceledException(cancellationToken);
            }
        }

        // Approval notification is always formatted deterministically by Axis, never by a model.
        var notification = new TaskNotification(
            taskId,
            taskTitle,
            TaskNotificationKind.ApprovalRequired,
            TaskNotificationFormatter.FormatApprovalRequired(taskId, taskTitle, pending),
            pending,
            _timeProvider.GetUtcNow());
        await NotifySafelyAsync(notification).ConfigureAwait(false);

        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(),
            tcs);

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(run.PendingApprovalCompletion, tcs))
                {
                    run.PendingApprovalCompletion = null;
                    run.PendingApproval = null;
                }
            }
        }
    }

    /// <summary>
    /// Delivers a notification without letting a notifier failure corrupt task state or bypass permission gates.
    /// Returns false when delivery failed, so callers keep <c>notification_pending</c> set and the notice is
    /// replayed by <see cref="ConsumePendingNotifications"/> on the next start.
    /// </summary>
    private async Task<bool> NotifySafelyAsync(TaskNotification notification)
    {
        try
        {
            await _notifier.NotifyAsync(notification, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task AwaitWorkerQuietlyAsync(Task worker)
    {
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Worker exceptions are already recorded on the task record.
        }
    }

    public static string NormalizeTitle(string? title, string prompt)
    {
        if (string.IsNullOrWhiteSpace(title))
            return DeriveTitle(prompt);
        var sanitized = TaskNotificationFormatter.SanitizeSingleLine(title);
        return string.IsNullOrWhiteSpace(sanitized) ? DeriveTitle(prompt) : sanitized;
    }

    public static string DeriveTitle(string prompt)
    {
        var singleLine = TaskNotificationFormatter.SanitizeSingleLine(prompt, "Background task");
        if (singleLine.Length <= 80)
            return singleLine;
        return TaskNotificationFormatter.TruncateForDisplay(singleLine, 77).TrimEnd() + "...";
    }

    private sealed class ActiveRun(long taskId)
    {
        public long TaskId { get; } = taskId;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task WorkerTask { get; set; } = Task.CompletedTask;
        public bool PauseRequested { get; set; }
        public bool CancelRequested { get; set; }
        public bool ShutdownRequested { get; set; }
        public TaskCompletionSource<bool>? PendingApprovalCompletion { get; set; }
        public PendingTaskApproval? PendingApproval { get; set; }
    }

    private sealed class TaskScopedApproval(
        BackgroundTaskManager manager,
        long taskId,
        string taskTitle,
        ActiveRun run) : IUserApproval
    {
        public Task<bool> RequestAsync(
            ToolDefinition tool,
            JsonElement arguments,
            string reason,
            CancellationToken cancellationToken) =>
            manager.RequestApprovalAsync(taskId, taskTitle, run, tool, arguments, reason, cancellationToken);
    }
}
