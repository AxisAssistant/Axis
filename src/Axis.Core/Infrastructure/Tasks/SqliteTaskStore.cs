using System.Globalization;
using Axis.Core.Application;
using Axis.Core.Contracts;
using Axis.Core.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Axis.Core.Infrastructure.Tasks;

/// <summary>SQLite-backed durable store for background tasks and recurring schedules (WAL mode).</summary>
public sealed class SqliteTaskStore : ITaskStore
{
    private const int CurrentSchemaVersion = 3;
    private const int MaxTitleLength = 200;
    private const int MaxPromptLength = 8_000;
    private readonly string _connectionString;

    public SqliteTaskStore(string databasePath)
    {
        var fullPath = SqliteDatabase.PrepareDatabasePath(databasePath, "Task");
        _connectionString = SqliteDatabase.CreateConnectionString(fullPath);
        EnsureSchema();
    }

    public BackgroundTaskRecord CreateTask(
        string title,
        string prompt,
        long? recurringTaskId = null,
        DateTimeOffset? nowUtc = null)
    {
        var normalizedTitle = ValidateTitle(title);
        var normalizedPrompt = ValidatePrompt(prompt);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var nowText = FormatTimestamp(now);

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO background_tasks (
                title, prompt, status, progress_message, recurring_task_id, created_utc, updated_utc, notification_pending
            )
            VALUES ($title, $prompt, $status, $progress, $recurringId, $created, $updated, 0);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$title", normalizedTitle);
        command.Parameters.AddWithValue("$prompt", normalizedPrompt);
        command.Parameters.AddWithValue("$status", BackgroundTaskStatus.Pending.ToString());
        command.Parameters.AddWithValue("$progress", "Queued.");
        command.Parameters.AddWithValue("$recurringId", recurringTaskId.HasValue ? recurringTaskId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$created", nowText);
        command.Parameters.AddWithValue("$updated", nowText);
        var id = (long)command.ExecuteScalar()!;
        return new BackgroundTaskRecord(
            id,
            normalizedTitle,
            normalizedPrompt,
            BackgroundTaskStatus.Pending,
            "Queued.",
            Result: null,
            ErrorMessage: null,
            CheckpointJson: null,
            PendingApproval: null,
            recurringTaskId,
            now,
            now,
            StartedUtc: null,
            CompletedUtc: null,
            NotificationPending: false);
    }

    public BackgroundTaskRecord? GetTask(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, prompt, status, progress_message, result, error_message, checkpoint_json,
                   pending_approval_tool, pending_approval_args, pending_approval_reason, pending_approval_utc,
                   recurring_task_id, created_utc, updated_utc, started_utc, completed_utc, notification_pending,
                   paused_by_user
            FROM background_tasks
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public IReadOnlyList<BackgroundTaskRecord> ListTasks(int limit = 100)
    {
        ValidateLimit(limit);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, prompt, status, progress_message, result, error_message, checkpoint_json,
                   pending_approval_tool, pending_approval_args, pending_approval_reason, pending_approval_utc,
                   recurring_task_id, created_utc, updated_utc, started_utc, completed_utc, notification_pending,
                   paused_by_user
            FROM background_tasks
            ORDER BY id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return ReadTasks(command);
    }

    public bool UpdateTaskState(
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
        bool pausedByUser = false)
    {
        if (!Enum.IsDefined(status))
            throw new ArgumentOutOfRangeException(nameof(status));

        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var nowText = FormatTimestamp(now);
        var terminalGuard = allowFromFailed
            ? "status NOT IN ('Completed', 'Cancelled')"
            : "status NOT IN ('Completed', 'Failed', 'Cancelled')";

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE background_tasks
            SET status = $status,
                progress_message = COALESCE($progress, progress_message),
                result = COALESCE($result, result),
                error_message = CASE
                    WHEN $clearError = 1 THEN NULL
                    ELSE COALESCE($error, error_message)
                END,
                checkpoint_json = CASE
                    WHEN $updateCheckpoint = 1 THEN $checkpoint
                    ELSE checkpoint_json
                END,
                pending_approval_tool = CASE
                    WHEN $setApproval = 1 THEN $approvalTool
                    WHEN $clearApproval = 1 THEN NULL
                    ELSE pending_approval_tool
                END,
                pending_approval_args = CASE
                    WHEN $setApproval = 1 THEN $approvalArgs
                    WHEN $clearApproval = 1 THEN NULL
                    ELSE pending_approval_args
                END,
                pending_approval_reason = CASE
                    WHEN $setApproval = 1 THEN $approvalReason
                    WHEN $clearApproval = 1 THEN NULL
                    ELSE pending_approval_reason
                END,
                pending_approval_utc = CASE
                    WHEN $setApproval = 1 THEN $approvalUtc
                    WHEN $clearApproval = 1 THEN NULL
                    ELSE pending_approval_utc
                END,
                started_utc = CASE
                    WHEN $setStarted = 1 AND started_utc IS NULL THEN $now
                    ELSE started_utc
                END,
                completed_utc = CASE
                    WHEN $clearCompleted = 1 THEN NULL
                    WHEN $setCompleted = 1 THEN $now
                    ELSE completed_utc
                END,
                notification_pending = CASE
                    WHEN $setNotificationPending = 1 THEN $notificationPending
                    ELSE notification_pending
                END,
                paused_by_user = $pausedByUser,
                updated_utc = $now
            WHERE id = $id
              AND {terminalGuard};
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$progress", (object?)progressMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)errorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$clearError", clearErrorMessage ? 1 : 0);
        var updateCheckpoint = checkpointJson is not null || !preserveCheckpoint;
        command.Parameters.AddWithValue("$updateCheckpoint", updateCheckpoint ? 1 : 0);
        command.Parameters.AddWithValue("$checkpoint", (object?)checkpointJson ?? DBNull.Value);
        var setApproval = pendingApproval is not null;
        command.Parameters.AddWithValue("$setApproval", setApproval ? 1 : 0);
        command.Parameters.AddWithValue("$clearApproval", clearPendingApproval ? 1 : 0);
        command.Parameters.AddWithValue("$approvalTool", (object?)pendingApproval?.ToolName ?? DBNull.Value);
        command.Parameters.AddWithValue("$approvalArgs", (object?)pendingApproval?.ArgumentsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$approvalReason", (object?)pendingApproval?.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$approvalUtc",
            pendingApproval is not null ? FormatTimestamp(pendingApproval.RequestedUtc.ToUniversalTime()) : DBNull.Value);
        command.Parameters.AddWithValue("$setStarted", setStartedUtc ? 1 : 0);
        command.Parameters.AddWithValue("$setCompleted", setCompletedUtc ? 1 : 0);
        command.Parameters.AddWithValue("$clearCompleted", clearCompletedUtc ? 1 : 0);
        command.Parameters.AddWithValue("$setNotificationPending", notificationPending.HasValue ? 1 : 0);
        command.Parameters.AddWithValue("$notificationPending", notificationPending == true ? 1 : 0);
        // Only a Paused task can be "paused by the user"; every other transition clears the mark.
        command.Parameters.AddWithValue("$pausedByUser", pausedByUser && status == BackgroundTaskStatus.Paused ? 1 : 0);
        command.Parameters.AddWithValue("$now", nowText);
        return command.ExecuteNonQuery() > 0;
    }

    public bool UpdateTaskProgress(
        long id,
        string progressMessage,
        string? checkpointJson = null,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(progressMessage);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE background_tasks
            SET progress_message = $progress,
                checkpoint_json = COALESCE($checkpoint, checkpoint_json),
                updated_utc = $now
            WHERE id = $id
              AND status NOT IN ('Completed', 'Failed', 'Cancelled');
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$progress", progressMessage);
        command.Parameters.AddWithValue("$checkpoint", (object?)checkpointJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        return command.ExecuteNonQuery() > 0;
    }

    public int RecoverInterruptedTasks(DateTimeOffset? nowUtc = null)
    {
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE background_tasks
            SET status = $paused,
                progress_message = $message,
                pending_approval_tool = NULL,
                pending_approval_args = NULL,
                pending_approval_reason = NULL,
                pending_approval_utc = NULL,
                paused_by_user = 0,
                updated_utc = $now
            WHERE status IN ('Pending', 'Running', 'WaitingApproval');
            """;
        command.Parameters.AddWithValue("$paused", BackgroundTaskStatus.Paused.ToString());
        command.Parameters.AddWithValue("$message", "Paused after Axis restart. Use /task resume <id> to continue.");
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        return command.ExecuteNonQuery();
    }

    public bool HasBlockingTaskForSchedule(long recurringTaskId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1
            FROM background_tasks
            WHERE recurring_task_id = $recurringId
              AND (status IN ('Pending', 'Running', 'WaitingApproval')
                   OR (status = 'Paused' AND paused_by_user = 1))
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$recurringId", recurringTaskId);
        return command.ExecuteScalar() is not null;
    }

    public IReadOnlyList<BackgroundTaskRecord> SupersedeInterruptedTasksForSchedule(
        long recurringTaskId,
        long newTaskId,
        DateTimeOffset? nowUtc = null)
    {
        var nowText = FormatTimestamp((nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime());
        const string interruptedRuns = """
            recurring_task_id = $recurringId
              AND id <> $newTaskId
              AND status = 'Paused'
              AND paused_by_user = 0
            """;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        IReadOnlyList<BackgroundTaskRecord> superseded;
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = $"""
                SELECT id, title, prompt, status, progress_message, result, error_message, checkpoint_json,
                       pending_approval_tool, pending_approval_args, pending_approval_reason, pending_approval_utc,
                       recurring_task_id, created_utc, updated_utc, started_utc, completed_utc, notification_pending,
                       paused_by_user
                FROM background_tasks
                WHERE {interruptedRuns}
                ORDER BY id ASC;
                """;
            select.Parameters.AddWithValue("$recurringId", recurringTaskId);
            select.Parameters.AddWithValue("$newTaskId", newTaskId);
            superseded = ReadTasks(select);
        }

        if (superseded.Count > 0)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = $"""
                UPDATE background_tasks
                SET status = $cancelled,
                    progress_message = $message,
                    checkpoint_json = NULL,
                    pending_approval_tool = NULL,
                    pending_approval_args = NULL,
                    pending_approval_reason = NULL,
                    pending_approval_utc = NULL,
                    completed_utc = $now,
                    updated_utc = $now
                WHERE {interruptedRuns};
                """;
            update.Parameters.AddWithValue("$cancelled", BackgroundTaskStatus.Cancelled.ToString());
            update.Parameters.AddWithValue("$message", "Superseded by a newer scheduled run.");
            update.Parameters.AddWithValue("$recurringId", recurringTaskId);
            update.Parameters.AddWithValue("$newTaskId", newTaskId);
            update.Parameters.AddWithValue("$now", nowText);
            update.ExecuteNonQuery();
        }

        transaction.Commit();
        return superseded;
    }

    public IReadOnlyList<BackgroundTaskRecord> ConsumePendingNotifications(DateTimeOffset? nowUtc = null)
    {
        var nowText = FormatTimestamp((nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime());
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        IReadOnlyList<BackgroundTaskRecord> pending;
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT id, title, prompt, status, progress_message, result, error_message, checkpoint_json,
                       pending_approval_tool, pending_approval_args, pending_approval_reason, pending_approval_utc,
                       recurring_task_id, created_utc, updated_utc, started_utc, completed_utc, notification_pending,
                       paused_by_user
                FROM background_tasks
                WHERE notification_pending = 1
                ORDER BY id ASC;
                """;
            pending = ReadTasks(select);
        }

        if (pending.Count > 0)
        {
            using var clear = connection.CreateCommand();
            clear.Transaction = transaction;
            clear.CommandText = """
                UPDATE background_tasks
                SET notification_pending = 0,
                    updated_utc = $now
                WHERE notification_pending = 1;
                """;
            clear.Parameters.AddWithValue("$now", nowText);
            clear.ExecuteNonQuery();
        }

        transaction.Commit();
        return pending;
    }

    public bool MarkNotificationDelivered(long id, DateTimeOffset? nowUtc = null)
    {
        var nowText = FormatTimestamp((nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime());
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE background_tasks
            SET notification_pending = 0,
                updated_utc = $now
            WHERE id = $id
              AND notification_pending = 1;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", nowText);
        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteTask(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM background_tasks
            WHERE id = $id
              AND status IN ('Completed', 'Failed', 'Cancelled');
            """;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    public RecurringTaskRecord CreateRecurringTask(
        string title,
        string prompt,
        RecurringScheduleKind scheduleKind,
        int? intervalSeconds,
        string? dailyTime,
        DateTimeOffset nextRunUtc,
        DateTimeOffset? nowUtc = null)
    {
        var normalizedTitle = ValidateTitle(title);
        var normalizedPrompt = ValidatePrompt(prompt);
        ValidateRecurringSchedule(scheduleKind, intervalSeconds, dailyTime);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var next = nextRunUtc.ToUniversalTime();

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO recurring_tasks (
                title, prompt, schedule_kind, interval_seconds, daily_time, enabled,
                next_run_utc, last_run_utc, created_utc, updated_utc
            )
            VALUES ($title, $prompt, $kind, $interval, $dailyTime, 1, $nextRun, NULL, $created, $updated);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$title", normalizedTitle);
        command.Parameters.AddWithValue("$prompt", normalizedPrompt);
        command.Parameters.AddWithValue("$kind", scheduleKind.ToString());
        command.Parameters.AddWithValue("$interval", intervalSeconds.HasValue ? intervalSeconds.Value : DBNull.Value);
        command.Parameters.AddWithValue("$dailyTime", (object?)dailyTime ?? DBNull.Value);
        command.Parameters.AddWithValue("$nextRun", FormatTimestamp(next));
        command.Parameters.AddWithValue("$created", FormatTimestamp(now));
        command.Parameters.AddWithValue("$updated", FormatTimestamp(now));
        var id = (long)command.ExecuteScalar()!;
        return new RecurringTaskRecord(
            id,
            normalizedTitle,
            normalizedPrompt,
            scheduleKind,
            intervalSeconds,
            dailyTime,
            Enabled: true,
            next,
            LastRunUtc: null,
            now,
            now);
    }

    public RecurringTaskRecord? GetRecurringTask(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, prompt, schedule_kind, interval_seconds, daily_time, enabled,
                   next_run_utc, last_run_utc, created_utc, updated_utc
            FROM recurring_tasks
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRecurringTask(reader) : null;
    }

    public IReadOnlyList<RecurringTaskRecord> ListRecurringTasks(int limit = 100)
    {
        ValidateLimit(limit);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, prompt, schedule_kind, interval_seconds, daily_time, enabled,
                   next_run_utc, last_run_utc, created_utc, updated_utc
            FROM recurring_tasks
            ORDER BY id ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return ReadRecurringTasks(command);
    }

    public IReadOnlyList<RecurringTaskRecord> GetDueRecurringTasks(DateTimeOffset nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, prompt, schedule_kind, interval_seconds, daily_time, enabled,
                   next_run_utc, last_run_utc, created_utc, updated_utc
            FROM recurring_tasks
            WHERE enabled = 1
            ORDER BY next_run_utc ASC, id ASC;
            """;
        return ReadRecurringTasks(command)
            .Where(record => record.NextRunUtc <= now)
            .ToArray();
    }

    public bool UpdateRecurringTaskSchedule(
        long id,
        DateTimeOffset nextRunUtc,
        DateTimeOffset? lastRunUtc,
        DateTimeOffset? nowUtc = null)
    {
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE recurring_tasks
            SET next_run_utc = $nextRun,
                last_run_utc = COALESCE($lastRun, last_run_utc),
                updated_utc = $now
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$nextRun", FormatTimestamp(nextRunUtc.ToUniversalTime()));
        command.Parameters.AddWithValue(
            "$lastRun",
            lastRunUtc.HasValue ? FormatTimestamp(lastRunUtc.Value.ToUniversalTime()) : DBNull.Value);
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        return command.ExecuteNonQuery() > 0;
    }

    public bool SetRecurringTaskEnabled(
        long id,
        bool enabled,
        DateTimeOffset? nextRunUtc = null,
        DateTimeOffset? nowUtc = null)
    {
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE recurring_tasks
            SET enabled = $enabled,
                next_run_utc = COALESCE($nextRun, next_run_utc),
                updated_utc = $now
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue(
            "$nextRun",
            nextRunUtc.HasValue ? FormatTimestamp(nextRunUtc.Value.ToUniversalTime()) : DBNull.Value);
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteRecurringTask(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM recurring_tasks WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    private SqliteConnection Open() => SqliteDatabase.OpenConnection(_connectionString);

    private void EnsureSchema()
    {
        using var connection = Open();
        SqliteDatabase.EnableWalMode(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version > CurrentSchemaVersion)
            throw new InvalidOperationException($"Task database schema {version} is newer than supported schema {CurrentSchemaVersion}.");
        if (version == CurrentSchemaVersion)
            return;

        using var transaction = connection.BeginTransaction();
        using var migrate = connection.CreateCommand();
        migrate.Transaction = transaction;
        if (version == 0)
        {
            migrate.CommandText = """
                CREATE TABLE IF NOT EXISTS background_tasks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    title TEXT NOT NULL,
                    prompt TEXT NOT NULL,
                    status TEXT NOT NULL,
                    progress_message TEXT NULL,
                    result TEXT NULL,
                    error_message TEXT NULL,
                    checkpoint_json TEXT NULL,
                    pending_approval_tool TEXT NULL,
                    pending_approval_args TEXT NULL,
                    pending_approval_reason TEXT NULL,
                    pending_approval_utc TEXT NULL,
                    recurring_task_id INTEGER NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    started_utc TEXT NULL,
                    completed_utc TEXT NULL,
                    notification_pending INTEGER NOT NULL DEFAULT 0,
                    paused_by_user INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS ix_background_tasks_updated_utc ON background_tasks(updated_utc DESC, id DESC);
                CREATE INDEX IF NOT EXISTS ix_background_tasks_status ON background_tasks(status);
                CREATE INDEX IF NOT EXISTS ix_background_tasks_recurring ON background_tasks(recurring_task_id, status);

                CREATE TABLE IF NOT EXISTS recurring_tasks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    title TEXT NOT NULL,
                    prompt TEXT NOT NULL,
                    schedule_kind TEXT NOT NULL,
                    interval_seconds INTEGER NULL,
                    daily_time TEXT NULL,
                    enabled INTEGER NOT NULL,
                    next_run_utc TEXT NOT NULL,
                    last_run_utc TEXT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_recurring_tasks_due ON recurring_tasks(enabled, next_run_utc);

                PRAGMA user_version = 3;
                """;
            migrate.ExecuteNonQuery();
        }
        else
        {
            // Existing rows keep paused_by_user = 0: a task paused before this column existed is treated as
            // interrupted, which is how every paused scheduled run was treated until now.
            var addNotificationPending = version == 1
                ? "ALTER TABLE background_tasks ADD COLUMN notification_pending INTEGER NOT NULL DEFAULT 0;"
                : string.Empty;
            migrate.CommandText = $"""
                {addNotificationPending}
                ALTER TABLE background_tasks ADD COLUMN paused_by_user INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 3;
                """;
            migrate.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static IReadOnlyList<BackgroundTaskRecord> ReadTasks(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var items = new List<BackgroundTaskRecord>();
        while (reader.Read())
            items.Add(ReadTask(reader));
        return items;
    }

    private static BackgroundTaskRecord ReadTask(SqliteDataReader reader)
    {
        PendingTaskApproval? pendingApproval = null;
        if (!reader.IsDBNull(8))
        {
            pendingApproval = new PendingTaskApproval(
                reader.GetString(8),
                reader.IsDBNull(9) ? "{}" : reader.GetString(9),
                reader.IsDBNull(10) ? string.Empty : reader.GetString(10),
                reader.IsDBNull(11) ? DateTimeOffset.UtcNow : ParseTimestamp(reader.GetString(11)));
        }

        return new BackgroundTaskRecord(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            Enum.Parse<BackgroundTaskStatus>(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            pendingApproval,
            reader.IsDBNull(12) ? null : reader.GetInt64(12),
            ParseTimestamp(reader.GetString(13)),
            ParseTimestamp(reader.GetString(14)),
            reader.IsDBNull(15) ? null : ParseTimestamp(reader.GetString(15)),
            reader.IsDBNull(16) ? null : ParseTimestamp(reader.GetString(16)),
            !reader.IsDBNull(17) && reader.GetInt64(17) != 0,
            !reader.IsDBNull(18) && reader.GetInt64(18) != 0);
    }

    private static IReadOnlyList<RecurringTaskRecord> ReadRecurringTasks(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var items = new List<RecurringTaskRecord>();
        while (reader.Read())
            items.Add(ReadRecurringTask(reader));
        return items;
    }

    private static RecurringTaskRecord ReadRecurringTask(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        Enum.Parse<RecurringScheduleKind>(reader.GetString(3)),
        reader.IsDBNull(4) ? null : reader.GetInt32(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetInt64(6) != 0,
        ParseTimestamp(reader.GetString(7)),
        reader.IsDBNull(8) ? null : ParseTimestamp(reader.GetString(8)),
        ParseTimestamp(reader.GetString(9)),
        ParseTimestamp(reader.GetString(10)));

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static string ValidateTitle(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var trimmed = title.Trim();
        if (TaskNotificationFormatter.ContainsForbiddenDisplayCharacter(trimmed))
            throw new ArgumentException("Task title cannot contain newlines, control characters, or Unicode format characters.", nameof(title));
        if (trimmed.Length > MaxTitleLength)
            throw new ArgumentException($"Task title cannot exceed {MaxTitleLength} characters.", nameof(title));
        return trimmed;
    }

    private static string ValidatePrompt(string prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var trimmed = prompt.Trim();
        if (trimmed.Length > MaxPromptLength)
            throw new ArgumentException($"Task prompt cannot exceed {MaxPromptLength} characters.", nameof(prompt));
        return trimmed;
    }

    private static void ValidateRecurringSchedule(RecurringScheduleKind kind, int? intervalSeconds, string? dailyTime)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (kind == RecurringScheduleKind.Interval)
        {
            if (intervalSeconds is null or < 10)
                throw new ArgumentOutOfRangeException(nameof(intervalSeconds), "Interval must be at least 10 seconds.");
            return;
        }

        if (string.IsNullOrWhiteSpace(dailyTime) ||
            !TimeOnly.TryParseExact(dailyTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Daily schedule time must use HH:mm (24-hour) format.", nameof(dailyTime));
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 500.");
    }
}
