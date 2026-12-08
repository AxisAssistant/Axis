using System.Runtime.ExceptionServices;
using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>
/// Fires due recurring tasks while Axis is running. Missed runs accumulated while Axis was stopped
/// trigger at most once on startup, then advance next_run_utc strictly past now.
/// </summary>
public sealed class RecurringTaskScheduler : IAsyncDisposable
{
    private const int MaxFailureBackoffFactor = 60;
    private readonly ITaskStore _store;
    private readonly BackgroundTaskManager _taskManager;
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo _timeZone;
    private readonly TimeSpan _pollInterval;
    private readonly Action<Exception>? _onError;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public RecurringTaskScheduler(
        ITaskStore store,
        BackgroundTaskManager taskManager,
        TimeProvider? timeProvider = null,
        TimeZoneInfo? timeZone = null,
        TimeSpan? pollInterval = null,
        Action<Exception>? onError = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _taskManager = taskManager ?? throw new ArgumentNullException(nameof(taskManager));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _onError = onError;
        if (_pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");
    }

    public RecurringTaskRecord CreateSchedule(
        string prompt,
        RecurringScheduleKind kind,
        int? intervalSeconds,
        string? dailyTime,
        string? title = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var now = _timeProvider.GetUtcNow();
        var nextRun = RecurringScheduleCalculator.ComputeNextRunAfter(kind, intervalSeconds, dailyTime, now, _timeZone);
        var normalizedPrompt = prompt.Trim();
        var normalizedTitle = BackgroundTaskManager.NormalizeTitle(title, normalizedPrompt);
        return _store.CreateRecurringTask(normalizedTitle, normalizedPrompt, kind, intervalSeconds, dailyTime, nextRun, now);
    }

    public IReadOnlyList<RecurringTaskRecord> ListSchedules(int limit = 100) =>
        _store.ListRecurringTasks(limit);

    public bool PauseSchedule(long id) =>
        _store.SetRecurringTaskEnabled(id, enabled: false, nowUtc: _timeProvider.GetUtcNow());

    public bool ResumeSchedule(long id)
    {
        var schedule = _store.GetRecurringTask(id);
        if (schedule is null)
            return false;
        var now = _timeProvider.GetUtcNow();
        var nextRun = RecurringScheduleCalculator.ComputeNextRunAfter(schedule, now, _timeZone);
        return _store.SetRecurringTaskEnabled(id, enabled: true, nextRunUtc: nextRun, nowUtc: now);
    }

    public bool DeleteSchedule(long id) => _store.DeleteRecurringTask(id);

    /// <summary>
    /// Evaluates due recurring tasks once. Any schedule whose NextRunUtc &lt;= now runs at most once
    /// (coalescing missed runs while Axis was stopped), and its NextRunUtc advances strictly past now.
    /// </summary>
    public IReadOnlyList<BackgroundTaskRecord> ProcessDueSchedules(DateTimeOffset? overrideNowUtc = null)
    {
        lock (_gate)
        {
            if (_disposed)
                return Array.Empty<BackgroundTaskRecord>();

            var now = (overrideNowUtc ?? _timeProvider.GetUtcNow()).ToUniversalTime();
            var due = _store.GetDueRecurringTasks(now);
            if (due.Count == 0)
                return Array.Empty<BackgroundTaskRecord>();

            var started = new List<BackgroundTaskRecord>();
            List<Exception>? failures = null;
            foreach (var schedule in due)
            {
                try
                {
                    var nextRun = RecurringScheduleCalculator.ComputeNextRunAfter(schedule, now, _timeZone);
                    if (_store.HasBlockingTaskForSchedule(schedule.Id))
                    {
                        // Skip this occurrence while an earlier run is still in progress, or while a run the user
                        // paused is waiting for them to resume or cancel it.
                        _store.UpdateRecurringTaskSchedule(schedule.Id, nextRun, lastRunUtc: null, nowUtc: now);
                        continue;
                    }

                    // Start the run before moving the schedule on. If starting fails, the schedule is still due
                    // and the next check retries it, so the occurrence is not lost.
                    var task = _taskManager.StartTask(schedule.Prompt, schedule.Title, recurringTaskId: schedule.Id);
                    started.Add(task);

                    // Runs left Paused by a shutdown or restart are replaced by this one, so they do not pile up.
                    _taskManager.SupersedeInterruptedScheduleRuns(schedule.Id, task.Id);
                    _store.UpdateRecurringTaskSchedule(schedule.Id, nextRun, lastRunUtc: now, nowUtc: now);
                }
                catch (Exception exception) when (exception is not ObjectDisposedException and not OperationCanceledException)
                {
                    // One schedule failing must not hold back the others that are due in the same check.
                    (failures ??= []).Add(exception);
                }
            }

            if (failures is { Count: 1 })
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures is not null)
                throw new AggregateException("More than one recurring schedule could not be processed.", failures);
            return started;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loopTask is not null)
                return;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            // Catch up missed runs once immediately at startup before entering the periodic loop.
            try
            {
                ProcessDueSchedules();
            }
            catch (Exception exception) when (exception is not ObjectDisposedException)
            {
                _onError?.Invoke(exception);
            }
            _loopTask = Task.Run(() => RunLoopAsync(token));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            loop = _loopTask;
            cts = _cts;
            _loopTask = null;
            _cts = null;
        }

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Shutdown must not fail because of a transient scheduler loop exception.
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // A failed check leaves its schedules due, so they are retried. Back off while failures repeat
                // (2x, 4x ... up to 60x the poll interval) instead of retrying and reporting every poll.
                var delay = _pollInterval * Math.Min(MaxFailureBackoffFactor, 1 << Math.Min(consecutiveFailures, 6));
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                ProcessDueSchedules();
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception exception)
            {
                // Keep the scheduler loop alive across transient storage or I/O errors.
                consecutiveFailures++;
                _onError?.Invoke(exception);
            }
        }
    }
}
