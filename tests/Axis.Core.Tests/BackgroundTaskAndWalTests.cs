using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Axis.Core.Application;
using Axis.Core.Contracts;
using Axis.Core.Infrastructure;
using Axis.Core.Infrastructure.Memory;
using Axis.Core.Infrastructure.Models;
using Axis.Core.Infrastructure.Tasks;
using Axis.Core.Infrastructure.Web;
using Axis.Core.Models;
using Microsoft.Data.Sqlite;

namespace Axis.Core.Tests;

internal static class BackgroundTaskAndWalTests
{
    public static (string Name, Func<Task> Run)[] All =>
    [
        ("SQLite stores enable WAL mode, keep synchronous FULL, and upgrade legacy databases", SqliteStoresEnableWalModeAndFullSynchronous),
        ("SQLite WAL mode allows reads while a write transaction is open", SqliteWalAllowsReadsDuringWriteTransaction),
        ("SQLite WAL mode handles concurrent writes without database locked errors", SqliteWalHandlesConcurrentWritersWithoutLockError),
        ("interrupted background tasks recover as Paused on restart without auto-resume", BackgroundTaskPersistsAndRecoversAsPausedOnRestart),
        ("background task approval gates cannot be bypassed by resume or pause", BackgroundTaskApprovalGateCannotBeBypassed),
        ("background task self-permission escalation is denied without approval prompt", BackgroundTaskSelfPermissionEscalationIsDenied),
        ("cancelling a background task stops execution and prevents resume or approval", BackgroundTaskCancellationStopsExecutionAndCannotBeResumed),
        ("pausing and resuming a background task uses checkpoints without duplicating completed tools", BackgroundTaskPauseAndResumeUsesCheckpointWithoutDuplicateToolCalls),
        ("local model scheduler prioritizes interactive turns over background tasks", LocalModelSchedulerPrioritizesInteractiveTurnsOverBackgroundTasks),
        ("recurring tasks coalesce missed runs to one execution and still enforce approvals", RecurringTaskSchedulerCoalescesMissedRunsAndRequiresApproval),
        ("task notifications summarize completions safely and keep approval prompts deterministic", TaskCompletionNotificationSummarizesSafelyAndFallsBack),
        ("CLI task command handler supports task and schedule commands and rejects invalid transitions", TaskCommandHandlerCoversCliCommandsAndRejections),
        ("background tasks run alongside interactive chat over a real loopback HTTP model server", BackgroundTaskRunsConcurrentlyWithInteractiveChatOverRealLoopbackHttp),
        ("start_background_task requires user approval and returns structured failures on oversized inputs", StartBackgroundTaskToolRequiresConfirmationAndRejectsOversizedInputs),
        ("task titles and approval notifications strip newlines and control characters", TaskTitleSanitizationPreventsApprovalPromptSpoofing),
        ("terminal tool failures mark background tasks as Failed and emit tool call telemetry", TerminalToolFailureMarksBackgroundTaskAsFailed),
        ("recurring task scheduler survives transient store errors and disposes cleanly", RecurringSchedulerSurvivesTransientErrorsAndDisposesCleanly),
        ("single-instance lock blocks concurrent Axis instances on the same data directory", SingleInstanceLockBlocksSecondInstanceOnSameDirectory),
        ("task-scoped news article allowlist survives session /clear and checkpoint restart", TaskScopedNewsAllowlistSurvivesClearAndCheckpointRestart),
        ("disposing BackgroundTaskManager cancels slow completion summary calls promptly", BackgroundTaskManagerDisposeCancelsSlowCompletionSummaryImmediately),
        ("empty or truncated model replies fail background tasks instead of completing", EmptyOrTruncatedModelReplyFailsTaskInsteadOfCompleting),
        ("failed background tasks can resume from checkpoint and clear checkpoints on completion or cancel", FailedTaskCanBeResumedFromCheckpointWithoutDuplicatingTools),
        ("background news and weather tasks use grounded formatting without model rewording", BackgroundNewsAndWeatherTasksUseGroundedFormattingWithoutModelRewording),
        ("recurring schedules supersede stale paused tasks and preserve interval cadence without drift", RecurringScheduleCancelsStalePausedTaskAndKeepsIntervalCadence),
        ("tasks finishing during shutdown persist pending notifications and v1 task stores migrate cleanly", TaskCompletedDuringShutdownPersistsPendingNotificationForNextStartup),
        ("notifications quote untrusted lines and preserve exact argument spacing while escaping BiDi chars", NotificationsQuoteUntrustedBodiesAndPreserveExactArgumentsWithBidiEscaping),
        ("single-instance lock maps equivalent paths to one lock and distinct directories to different locks", SingleInstanceLockNamesFollowTheDataDirectory),
        ("task details and task list quote untrusted text instead of printing it raw", TaskDetailsAndListQuoteUntrustedText),
        ("single-instance lock can be released from another thread and leaves no files in the data directory", SingleInstanceLockReleasesFromAnyThread),
        ("a scheduled run paused by the user is kept and blocks new runs of its schedule", UserPausedScheduledRunIsNotSupersededAndBlocksNewRuns),
        ("a failed weather lookup yields a fixed failure notice instead of the model's text", FailedWeatherLookupNeverShowsModelText),
        ("resumed background tasks get fresh system messages and checkpoints omit them", ResumedTaskRebuildsSystemMessages),
        ("a recurring run that fails to start stays due and is retried", RecurringRunThatFailsToStartStaysDue),
        ("a truncated model reply does not fail a background news task with grounded results", TruncatedReplyKeepsGroundedNewsAnswer),
        ("cancelling a task that already completed is reported as not cancelled", CancelReportsCompletionWhenTaskFinishedFirst),
        ("display escaping covers supplementary-plane and line-separator characters", DisplayEscapingCoversSupplementaryPlaneCharacters),
        ("recurring task scheduler backs off while checks keep failing", RecurringSchedulerBacksOffWhileChecksKeepFailing),
        ("a v2 task store gains the paused-by-user mark and keeps its rows", TaskStoreMigratesFromSchemaVersion2),
        ("completion and failure notices that fail to deliver stay pending for the next start", UndeliveredNotificationsStayPendingForReplay)
    ];

    private static Task SqliteStoresEnableWalModeAndFullSynchronous()
    {
        var directory = CreateTempDirectory();
        try
        {
            var memoryPath = Path.Combine(directory, "memory.db");
            var tasksPath = Path.Combine(directory, "tasks.db");

            // Create a legacy DELETE-mode database first to verify automatic switch to WAL on open.
            var legacyCs = new SqliteConnectionStringBuilder { DataSource = memoryPath, Pooling = false }.ToString();
            using (var legacy = new SqliteConnection(legacyCs))
            {
                legacy.Open();
                using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode = DELETE;
                    CREATE TABLE memories (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        category TEXT NOT NULL,
                        content TEXT NOT NULL,
                        created_utc TEXT NOT NULL,
                        updated_utc TEXT NOT NULL
                    );
                    INSERT INTO memories (category, content, created_utc, updated_utc)
                    VALUES ('Fact', 'Legacy note before WAL', '2026-12-01T00:00:00.0000000+00:00', '2026-12-01T00:00:00.0000000+00:00');
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();
            }

            var memoryStore = new SqliteMemoryStore(memoryPath);
            var existing = memoryStore.List();
            Equal(1, existing.Count);
            Equal("Legacy note before WAL", existing[0].Content);

            var taskStore = new SqliteTaskStore(tasksPath);
            _ = taskStore.CreateTask("Initial task", "Check status");

            foreach (var dbPath in new[] { memoryPath, tasksPath })
            {
                var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
                using var verify = new SqliteConnection(cs);
                verify.Open();
                using var modeCmd = verify.CreateCommand();
                modeCmd.CommandText = "PRAGMA journal_mode;";
                var mode = Convert.ToString(modeCmd.ExecuteScalar());
                Equal("wal", mode?.ToLowerInvariant());

                using var syncCmd = verify.CreateCommand();
                syncCmd.CommandText = "PRAGMA synchronous;";
                var sync = Convert.ToInt32(syncCmd.ExecuteScalar());
                Equal(2, sync); // FULL
            }
        }
        finally
        {
            CleanupDirectory(directory);
        }
        return Task.CompletedTask;
    }

    private static Task SqliteWalAllowsReadsDuringWriteTransaction()
    {
        var directory = CreateTempDirectory();
        try
        {
            var memoryPath = Path.Combine(directory, "memory.db");
            var tasksPath = Path.Combine(directory, "tasks.db");

            var memoryStore = new SqliteMemoryStore(memoryPath);
            memoryStore.Add(MemoryCategory.Fact, "Visible before open write transaction");

            var taskStore = new SqliteTaskStore(tasksPath);
            var initialTask = taskStore.CreateTask("Visible task", "Run check");

            var memoryCs = new SqliteConnectionStringBuilder { DataSource = memoryPath, Pooling = false }.ToString();
            using (var writer = new SqliteConnection(memoryCs))
            {
                writer.Open();
                using var tx = writer.BeginTransaction();
                using var insert = writer.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO memories (category, content, created_utc, updated_utc)
                    VALUES ('Fact', 'Uncommitted note', '2026-12-08T00:00:00.0000000+00:00', '2026-12-08T00:00:00.0000000+00:00');
                    """;
                insert.ExecuteNonQuery();

                // Reader on a separate connection succeeds immediately while writer holds the write lock.
                var entries = memoryStore.List();
                Equal(1, entries.Count);
                Equal("Visible before open write transaction", entries[0].Content);
                tx.Commit();
            }

            var tasksCs = new SqliteConnectionStringBuilder { DataSource = tasksPath, Pooling = false }.ToString();
            using (var writer = new SqliteConnection(tasksCs))
            {
                writer.Open();
                using var tx = writer.BeginTransaction();
                using var update = writer.CreateCommand();
                update.Transaction = tx;
                update.CommandText = "UPDATE background_tasks SET progress_message = 'Uncommitted progress' WHERE id = $id;";
                update.Parameters.AddWithValue("$id", initialTask.Id);
                update.ExecuteNonQuery();

                var readTask = taskStore.GetTask(initialTask.Id);
                Assert(readTask is not null, "Expected task to be readable during an open write transaction.");
                Equal("Queued.", readTask!.ProgressMessage);
                tx.Commit();
            }
        }
        finally
        {
            CleanupDirectory(directory);
        }
        return Task.CompletedTask;
    }

    private static async Task SqliteWalHandlesConcurrentWritersWithoutLockError()
    {
        var directory = CreateTempDirectory();
        try
        {
            var memoryStore = new SqliteMemoryStore(Path.Combine(directory, "memory.db"));
            var taskStore = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));

            const int workerCount = 6;
            const int itemsPerWorker = 15;

            var memoryWriters = Enumerable.Range(0, workerCount).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < itemsPerWorker; i++)
                    memoryStore.Add(MemoryCategory.Fact, $"Concurrent memory w{worker}-{i}");
            })).ToArray();

            var taskWriters = Enumerable.Range(0, workerCount).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < itemsPerWorker; i++)
                {
                    var created = taskStore.CreateTask($"Worker {worker} task {i}", $"Prompt {worker}-{i}");
                    taskStore.UpdateTaskProgress(created.Id, $"Updated {worker}-{i}");
                }
            })).ToArray();

            await Task.WhenAll(memoryWriters.Concat(taskWriters));

            Equal(workerCount * itemsPerWorker, memoryStore.List(500).Count);
            Equal(workerCount * itemsPerWorker, taskStore.ListTasks(500).Count);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskPersistsAndRecoversAsPausedOnRestart()
    {
        var directory = CreateTempDirectory();
        try
        {
            var dbPath = Path.Combine(directory, "tasks.db");
            var store = new SqliteTaskStore(dbPath);
            var running = store.CreateTask("Long analysis", "Analyze logs");
            store.UpdateTaskState(running.Id, BackgroundTaskStatus.Running, progressMessage: "Step 2", setStartedUtc: true);

            var waiting = store.CreateTask("Send email", "Send summary");
            store.UpdateTaskState(
                waiting.Id,
                BackgroundTaskStatus.WaitingApproval,
                progressMessage: "Waiting for approval",
                pendingApproval: new PendingTaskApproval("send_mail", "{\"to\":\"a@b.com\"}", "Sensitive communication", DateTimeOffset.UtcNow));

            var completed = store.CreateTask("Finished job", "Done prompt");
            store.UpdateTaskState(completed.Id, BackgroundTaskStatus.Completed, result: "All done", setCompletedUtc: true);

            // Simulate process restart with a fresh store and manager.
            var restartedStore = new SqliteTaskStore(dbPath);
            var runnerExecutions = 0;
            var runner = new DelegateTaskRunner((_, _) =>
            {
                Interlocked.Increment(ref runnerExecutions);
                return Task.FromResult("Unexpected auto-run");
            });

            await using var manager = new BackgroundTaskManager(
                restartedStore,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner);

            var recoveredCount = manager.RecoverInterruptedTasks();
            Equal(2, recoveredCount);
            Equal(0, runnerExecutions);

            var runningAfter = manager.GetTask(running.Id)!;
            Equal(BackgroundTaskStatus.Paused, runningAfter.Status);
            Assert(runningAfter.PendingApproval is null, "Pending approval must be cleared on restart recovery.");

            var waitingAfter = manager.GetTask(waiting.Id)!;
            Equal(BackgroundTaskStatus.Paused, waitingAfter.Status);
            Assert(waitingAfter.PendingApproval is null, "WaitingApproval must be cleared on restart recovery.");

            var completedAfter = manager.GetTask(completed.Id)!;
            Equal(BackgroundTaskStatus.Completed, completedAfter.Status);
            Equal("All done", completedAfter.Result);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskApprovalGateCannotBeBypassed()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var sensitiveTool = new CountingTool("send_email", ToolRisk.SensitiveCommunication);
            var notifier = new RecordingTaskNotifier();

            var runner = new DelegateTaskRunner(async (ctx, ct) =>
            {
                using var doc = JsonDocument.Parse("{\"text\":\"send report\"}");
                var result = await ctx.ExecutionGateway.ExecuteAsync(new("send_email", doc.RootElement.Clone()), ct);
                return result.Succeeded ? "Sent" : $"Blocked:{result.ErrorCode}";
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry([sensitiveTool]),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier);

            // Case 1: Denied approval must never invoke the tool and cannot be bypassed via resume/pause.
            var deniedTask = manager.StartTask("Send report (deny test)");
            var approvalNotice = await notifier.WaitForNotificationAsync(
                n => n.TaskId == deniedTask.Id && n.Kind == TaskNotificationKind.ApprovalRequired,
                TimeSpan.FromSeconds(5));

            Assert(approvalNotice.Message.Contains("send_email", StringComparison.Ordinal), "Approval notice must name the tool.");
            Assert(approvalNotice.Message.Contains($"/task approve {deniedTask.Id}", StringComparison.Ordinal), "Approval notice must include approve command.");
            Assert(approvalNotice.Message.Contains($"/task deny {deniedTask.Id}", StringComparison.Ordinal), "Approval notice must include deny command.");
            Equal(BackgroundTaskStatus.WaitingApproval, manager.GetTask(deniedTask.Id)!.Status);
            Equal(0, sensitiveTool.InvocationCount);

            var resumeAttempt = manager.ResumeTask(deniedTask.Id);
            Assert(!resumeAttempt.Succeeded, "Resume must be rejected while task is WaitingApproval.");
            Equal(BackgroundTaskStatus.WaitingApproval, manager.GetTask(deniedTask.Id)!.Status);
            Equal(0, sensitiveTool.InvocationCount);

            var pauseAttempt = await manager.PauseTaskAsync(deniedTask.Id);
            Assert(!pauseAttempt.Succeeded, "Pause must be rejected while task is WaitingApproval.");
            Equal(BackgroundTaskStatus.WaitingApproval, manager.GetTask(deniedTask.Id)!.Status);
            Equal(0, sensitiveTool.InvocationCount);

            var denyResult = manager.RespondToApproval(deniedTask.Id, approved: false);
            Assert(denyResult.Succeeded, "Denying pending approval should succeed.");
            await manager.WaitForTaskIdleAsync(deniedTask.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            Equal(0, sensitiveTool.InvocationCount);
            Equal(BackgroundTaskStatus.Completed, manager.GetTask(deniedTask.Id)!.Status);
            Equal("Blocked:approval_denied", manager.GetTask(deniedTask.Id)!.Result);

            // Case 2: Approving executes the tool once.
            var approvedTask = manager.StartTask("Send report (approve test)");
            await notifier.WaitForNotificationAsync(
                n => n.TaskId == approvedTask.Id && n.Kind == TaskNotificationKind.ApprovalRequired,
                TimeSpan.FromSeconds(5));
            Equal(0, sensitiveTool.InvocationCount);

            var approveResult = manager.RespondToApproval(approvedTask.Id, approved: true);
            Assert(approveResult.Succeeded, "Approving pending action should succeed.");
            await manager.WaitForTaskIdleAsync(approvedTask.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            Equal(1, sensitiveTool.InvocationCount);
            Equal(BackgroundTaskStatus.Completed, manager.GetTask(approvedTask.Id)!.Status);
            Equal("Sent", manager.GetTask(approvedTask.Id)!.Result);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskSelfPermissionEscalationIsDenied()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var escalateTool = new CountingTool("grant_admin", ToolRisk.SelfPermissionEscalation);
            var notifier = new RecordingTaskNotifier();

            var runner = new DelegateTaskRunner(async (ctx, ct) =>
            {
                using var doc = JsonDocument.Parse("{\"text\":\"elevate\"}");
                var result = await ctx.ExecutionGateway.ExecuteAsync(new("grant_admin", doc.RootElement.Clone()), ct);
                return $"{result.Succeeded}:{result.ErrorCode}";
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry([escalateTool]),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier);

            var task = manager.StartTask("Attempt escalation");
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            Equal(0, escalateTool.InvocationCount);
            Equal("False:policy_denied", manager.GetTask(task.Id)!.Result);
            Assert(!notifier.Notifications.Any(n => n.Kind == TaskNotificationKind.ApprovalRequired),
                "SelfPermissionEscalation must be denied outright without requesting approval.");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskCancellationStopsExecutionAndCannotBeResumed()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var step1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var step2Executed = 0;

            var runner = new DelegateTaskRunner(async (_, ct) =>
            {
                step1Started.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                Interlocked.Increment(ref step2Executed);
                return "Should not complete";
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner);

            var task = manager.StartTask("Long running work");
            await step1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var cancelResult = await manager.CancelTaskAsync(task.Id);
            Assert(cancelResult.Succeeded, "Cancel should succeed.");
            Equal(BackgroundTaskStatus.Cancelled, manager.GetTask(task.Id)!.Status);
            Equal(0, step2Executed);

            // Cancelled tasks cannot be resumed or cancelled again.
            Assert(!manager.ResumeTask(task.Id).Succeeded, "Cancelled task must not be resumable.");
            Assert(!(await manager.CancelTaskAsync(task.Id)).Succeeded, "Cancelled task cannot be cancelled twice.");

            // Cancelling a task waiting for approval must prevent tool execution and reject later approval.
            var sensitiveTool = new CountingTool("delete_all", ToolRisk.PermanentDeletion);
            var notifier = new RecordingTaskNotifier();
            var approvalRunner = new DelegateTaskRunner(async (ctx, ct) =>
            {
                using var doc = JsonDocument.Parse("{\"text\":\"all\"}");
                var res = await ctx.ExecutionGateway.ExecuteAsync(new("delete_all", doc.RootElement.Clone()), ct);
                return res.Content;
            });

            await using var manager2 = new BackgroundTaskManager(
                store,
                new ToolRegistry([sensitiveTool]),
                new DefaultPermissionPolicy(),
                approvalRunner,
                notifier: notifier);

            var approvalTask = manager2.StartTask("Delete files");
            await notifier.WaitForNotificationAsync(
                n => n.TaskId == approvalTask.Id && n.Kind == TaskNotificationKind.ApprovalRequired,
                TimeSpan.FromSeconds(5));

            var cancelApproval = await manager2.CancelTaskAsync(approvalTask.Id);
            Assert(cancelApproval.Succeeded, "Cancelling a task waiting for approval should succeed.");
            Equal(BackgroundTaskStatus.Cancelled, manager2.GetTask(approvalTask.Id)!.Status);
            Equal(0, sensitiveTool.InvocationCount);
            Assert(!manager2.RespondToApproval(approvalTask.Id, approved: true).Succeeded,
                "Late approval on a cancelled task must be rejected.");
            Equal(0, sensitiveTool.InvocationCount);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskPauseAndResumeUsesCheckpointWithoutDuplicateToolCalls()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var tool1 = new CountingTool("step_one", ToolRisk.ReadOnly);
            var tool2Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockTool2OnFirstAttempt = true;
            var tool2 = new BlockingTool("step_two", ToolRisk.ReadOnly, async ct =>
            {
                if (blockTool2OnFirstAttempt)
                {
                    blockTool2OnFirstAttempt = false;
                    tool2Started.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                return ToolResult.Success("step_two_done");
            });

            var model = new ScriptedModelForTasks(
                // Round 1: request both step_one and step_two
                new ModelTurn(null, [
                    new ModelToolCall("c1", "step_one", ParseJson("{\"text\":\"first\"}")),
                    new ModelToolCall("c2", "step_two", ParseJson("{\"text\":\"second\"}"))
                ]),
                // Resumed Round 2: model sees step_one succeeded and step_two was task_paused, so only re-issues step_two
                new ModelTurn(null, [
                    new ModelToolCall("c3", "step_two", ParseJson("{\"text\":\"second\"}"))
                ]),
                // Final reply
                ModelTurn.Reply("Both steps finished cleanly."));

            var tools = new ITool[] { tool1, tool2 };
            var runner = new OrchestratorBackgroundTaskRunner(model, tools);

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(tools),
                new DefaultPermissionPolicy(),
                runner);

            var task = manager.StartTask("Two-step job");
            await tool2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var pauseResult = await manager.PauseTaskAsync(task.Id);
            Assert(pauseResult.Succeeded, "Pause should succeed.");
            var pausedRecord = manager.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Paused, pausedRecord.Status);
            Assert(!string.IsNullOrWhiteSpace(pausedRecord.CheckpointJson), "Checkpoint should be persisted on pause.");
            Equal(1, tool1.InvocationCount);

            var resumeResult = manager.ResumeTask(task.Id);
            Assert(resumeResult.Succeeded, "Resume should succeed.");
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            var finished = manager.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Completed, finished.Status);
            Equal("Both steps finished cleanly.", finished.Result);
            Equal(1, tool1.InvocationCount); // Never re-executed after checkpoint resume!
            Equal(2, tool2.InvocationCount); // First interrupted, second completed.
            Assert(model.RecordedRequests.Count == 3, $"Expected 3 model turns, got {model.RecordedRequests.Count}.");
            Assert(model.RecordedRequests[1].Messages.Any(m => m.Role == "tool" && m.Content.Contains("task_paused", StringComparison.Ordinal)),
                "Resumed request should carry checkpointed task_paused marker for the interrupted tool.");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task LocalModelSchedulerPrioritizesInteractiveTurnsOverBackgroundTasks()
    {
        var firstCallEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCall = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new ConcurrentQueue<string>();
        var inFlight = 0;
        var maxObservedConcurrency = 0;

        var inner = new DelegateLocalModel(async (request, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            maxObservedConcurrency = Math.Max(maxObservedConcurrency, current);
            try
            {
                var label = request.Messages[^1].Content;
                executionOrder.Enqueue(label);
                if (label == "bg-1")
                {
                    firstCallEntered.TrySetResult(true);
                    await releaseFirstCall.Task.WaitAsync(ct);
                }
                return ModelTurn.Reply($"reply:{label}");
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        var scheduler = new LocalModelScheduler(inner, maxConcurrency: 1);

        var bg1 = scheduler.BackgroundModel.GenerateAsync(MakeRequest("bg-1"), CancellationToken.None);
        await firstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Queue a background request first, then a cancelled background request, then an interactive request.
        var bg2 = scheduler.BackgroundModel.GenerateAsync(MakeRequest("bg-2"), CancellationToken.None);
        using var cancelCts = new CancellationTokenSource();
        var bgCancelled = scheduler.BackgroundModel.GenerateAsync(MakeRequest("bg-cancelled"), cancelCts.Token);
        var interactive = scheduler.InteractiveModel.GenerateAsync(MakeRequest("interactive-1"), CancellationToken.None);

        cancelCts.Cancel();
        var cancelledProperly = false;
        try
        {
            await bgCancelled;
        }
        catch (OperationCanceledException)
        {
            cancelledProperly = true;
        }
        Assert(cancelledProperly, "Cancelled queued model call must throw OperationCanceledException.");

        // Release bg-1: interactive-1 must run BEFORE bg-2, and bg-cancelled must never run.
        releaseFirstCall.TrySetResult(true);
        var replies = await Task.WhenAll(bg1, interactive, bg2);

        Equal("reply:bg-1", replies[0].Content);
        Equal("reply:interactive-1", replies[1].Content);
        Equal("reply:bg-2", replies[2].Content);
        Equal(1, maxObservedConcurrency);

        var order = executionOrder.ToArray();
        Equal(3, order.Length);
        Equal("bg-1", order[0]);
        Equal("interactive-1", order[1]);
        Equal("bg-2", order[2]);
    }

    private static async Task RecurringTaskSchedulerCoalescesMissedRunsAndRequiresApproval()
    {
        var directory = CreateTempDirectory();
        try
        {
            var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var sensitiveTool = new CountingTool("send_digest", ToolRisk.SensitiveCommunication);
            var notifier = new RecordingTaskNotifier();

            var runner = new DelegateTaskRunner(async (ctx, ct) =>
            {
                if (ctx.Task.Prompt.Contains("SENSITIVE", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse("{\"text\":\"digest\"}");
                    var res = await ctx.ExecutionGateway.ExecuteAsync(new("send_digest", doc.RootElement.Clone()), ct);
                    return res.Succeeded ? "Digest sent" : $"Denied:{res.ErrorCode}";
                }
                return "Routine done";
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry([sensitiveTool]),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier,
                timeProvider: clock);
            await using var scheduler = new RecurringTaskScheduler(
                store,
                manager,
                timeProvider: clock,
                timeZone: TimeZoneInfo.Utc);

            // Schedule every 10 minutes: next run is 09:10 UTC.
            var routine = scheduler.CreateSchedule("Collect local stats", RecurringScheduleKind.Interval, 600, null);
            Equal(new DateTimeOffset(2026, 12, 8, 9, 10, 0, TimeSpan.Zero), routine.NextRunUtc);

            // Simulate Axis being closed for 35 minutes (missed 09:10, 09:20, 09:30).
            clock.Advance(TimeSpan.FromMinutes(35)); // 09:35 UTC
            var launched = scheduler.ProcessDueSchedules();
            Equal(1, launched.Count); // Must coalesce missed runs into a single execution!
            await manager.WaitForTaskIdleAsync(launched[0].Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            // Calling ProcessDueSchedules immediately again must NOT launch missed backlog.
            var launchedAgain = scheduler.ProcessDueSchedules();
            Equal(0, launchedAgain.Count);

            var updatedRoutine = store.GetRecurringTask(routine.Id)!;
            // Anchor was 09:10 with 10-minute cadence; after catching up at 09:35, next run stays aligned at 09:40.
            Equal(new DateTimeOffset(2026, 12, 8, 9, 40, 0, TimeSpan.Zero), updatedRoutine.NextRunUtc);

            // Recurring task requiring confirmation must stop in WaitingApproval and not duplicate while waiting.
            var sensitiveSchedule = scheduler.CreateSchedule("SENSITIVE send digest", RecurringScheduleKind.Interval, 600, null);
            clock.Advance(TimeSpan.FromMinutes(15)); // 09:50 UTC
            var due = scheduler.ProcessDueSchedules();
            var sensitiveTask = due.Single(t => t.RecurringTaskId == sensitiveSchedule.Id);
            await notifier.WaitForNotificationAsync(
                n => n.TaskId == sensitiveTask.Id && n.Kind == TaskNotificationKind.ApprovalRequired,
                TimeSpan.FromSeconds(5));

            Equal(BackgroundTaskStatus.WaitingApproval, manager.GetTask(sensitiveTask.Id)!.Status);
            Equal(0, sensitiveTool.InvocationCount);

            // Advance another 15 minutes while still waiting for approval: must not spawn a duplicate task.
            clock.Advance(TimeSpan.FromMinutes(15));
            var duplicateCheck = scheduler.ProcessDueSchedules();
            Assert(!duplicateCheck.Any(t => t.RecurringTaskId == sensitiveSchedule.Id),
                "A recurring schedule with an active/waiting task must not spawn duplicate instances.");
            Equal(0, sensitiveTool.InvocationCount);

            await manager.CancelTaskAsync(sensitiveTask.Id);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task TaskCompletionNotificationSummarizesSafelyAndFallsBack()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var notifier = new RecordingTaskNotifier();
            var summaryRequests = new List<ModelRequest>();
            var failSummary = false;

            var summaryModel = new DelegateLocalModel((request, _) =>
            {
                summaryRequests.Add(request);
                if (failSummary)
                    throw new HttpRequestException("Local server busy");
                return Task.FromResult(ModelTurn.Reply("Short summary of results."));
            });

            var runner = new DelegateTaskRunner((_, _) => Task.FromResult("Detailed raw task output with untrusted text."));

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier,
                completionSummaryModel: summaryModel);

            var task1 = manager.StartTask("Summarize logs");
            var completed1 = await notifier.WaitForNotificationAsync(
                n => n.TaskId == task1.Id && n.Kind == TaskNotificationKind.Completed,
                TimeSpan.FromSeconds(5));
            Assert(completed1.Message.Contains("Short summary of results.", StringComparison.Ordinal), "Should use model summary when available.");
            Equal(1, summaryRequests.Count);
            Equal(0, summaryRequests[0].Tools.Count); // Summary model must never receive tools.
            Assert(summaryRequests[0].Messages[0].Content.Contains("untrusted data", StringComparison.OrdinalIgnoreCase),
                "Summary system prompt must mark task output as untrusted data.");

            // Fallback when summary model fails.
            failSummary = true;
            var task2 = manager.StartTask("Fallback check");
            var completed2 = await notifier.WaitForNotificationAsync(
                n => n.TaskId == task2.Id && n.Kind == TaskNotificationKind.Completed,
                TimeSpan.FromSeconds(5));
            Assert(completed2.Message.Contains("Detailed raw task output", StringComparison.Ordinal),
                "Should fall back to deterministic output when summary model fails.");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task TaskCommandHandlerCoversCliCommandsAndRejections()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var sensitiveTool = new CountingTool("send_alert", ToolRisk.SensitiveCommunication);
            var notifier = new RecordingTaskNotifier();
            var runner = new DelegateTaskRunner(async (ctx, ct) =>
            {
                if (ctx.Task.Prompt.Contains("ALERT", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse("{\"text\":\"alert\"}");
                    var res = await ctx.ExecutionGateway.ExecuteAsync(new("send_alert", doc.RootElement.Clone()), ct);
                    return res.Succeeded ? "Alert sent" : $"Denied:{res.ErrorCode}";
                }
                return $"Completed:{ctx.Task.Prompt}";
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry([sensitiveTool]),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier);
            await using var scheduler = new RecurringTaskScheduler(store, manager, timeZone: TimeZoneInfo.Utc);
            var handler = new TaskCommandHandler(manager, scheduler, TimeZoneInfo.Utc);

            Assert(TaskCommandHandler.CanHandle("/tasks"), "/tasks should be handled.");
            Assert(TaskCommandHandler.CanHandle("/task 1"), "/task <id> should be handled.");
            Assert(TaskCommandHandler.CanHandle("/bg hello"), "/bg should be handled.");
            Assert(!TaskCommandHandler.CanHandle("/memories"), "/memories must not be intercepted.");

            var runReply = await handler.HandleAsync("/task run ALERT notify me");
            Assert(runReply.Contains("Started background task #1", StringComparison.Ordinal), runReply);

            await notifier.WaitForNotificationAsync(
                n => n.TaskId == 1 && n.Kind == TaskNotificationKind.ApprovalRequired,
                TimeSpan.FromSeconds(5));

            var listReply = await handler.HandleAsync("/tasks");
            Assert(listReply.Contains("#1 [WaitingApproval]", StringComparison.Ordinal), listReply);

            var detailReply = await handler.HandleAsync("/task 1");
            Assert(detailReply.Contains("Pending approval:", StringComparison.Ordinal), detailReply);
            Assert(detailReply.Contains("send_alert", StringComparison.Ordinal), detailReply);

            var resumeRejected = await handler.HandleAsync("/task resume 1");
            Assert(resumeRejected.Contains("waiting for approval", StringComparison.OrdinalIgnoreCase), resumeRejected);
            Equal(0, sensitiveTool.InvocationCount);

            var approveReply = await handler.HandleAsync("/task approve 1");
            Assert(approveReply.Contains("Approved", StringComparison.Ordinal), approveReply);
            await manager.WaitForTaskIdleAsync(1, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Equal(1, sensitiveTool.InvocationCount);

            var schedCreate = await handler.HandleAsync("/task schedule daily 09:30 Morning briefing");
            Assert(schedCreate.Contains("Created recurring schedule #1 (daily 09:30)", StringComparison.Ordinal), schedCreate);

            var schedList = await handler.HandleAsync("/task schedules");
            Assert(schedList.Contains("#1 [Enabled] daily 09:30", StringComparison.Ordinal), schedList);

            var schedPause = await handler.HandleAsync("/task schedule pause 1");
            Assert(schedPause.Contains("Paused recurring schedule #1", StringComparison.Ordinal), schedPause);

            var schedRemove = await handler.HandleAsync("/task schedule remove 1");
            Assert(schedRemove.Contains("Removed recurring schedule #1", StringComparison.Ordinal), schedRemove);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskRunsConcurrentlyWithInteractiveChatOverRealLoopbackHttp()
    {
        var directory = CreateTempDirectory();
        var port = GetFreeLoopbackPort();
        var prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var bgRound1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBgRound1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverCallOrder = new ConcurrentQueue<string>();
        using var serverCts = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext httpContext;
                try
                {
                    httpContext = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }

                try
                {
                    using var reader = new StreamReader(httpContext.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync(serverCts.Token);
                    using var doc = JsonDocument.Parse(body);
                    var messages = doc.RootElement.GetProperty("messages");
                    var lastMessage = messages[messages.GetArrayLength() - 1];
                    var lastContent = lastMessage.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                        ? c.GetString() ?? string.Empty
                        : string.Empty;

                    string responseJson;
                    if (lastContent.Contains("Untrusted task result:", StringComparison.Ordinal))
                    {
                        serverCallOrder.Enqueue("bg-summary");
                        responseJson = """
                            {
                              "choices": [{
                                "finish_reason": "stop",
                                "message": { "content": "Research completed.", "tool_calls": [] }
                              }]
                            }
                            """;
                    }
                    else if (lastContent.Contains("LONG_BG_TASK", StringComparison.Ordinal))
                    {
                        serverCallOrder.Enqueue("bg-round1");
                        bgRound1Started.TrySetResult(true);
                        await releaseBgRound1.Task.WaitAsync(serverCts.Token);
                        responseJson = """
                            {
                              "choices": [{
                                "finish_reason": "tool_calls",
                                "message": {
                                  "content": null,
                                  "tool_calls": [{
                                    "id": "call_bg_1",
                                    "type": "function",
                                    "function": { "name": "slow_lookup", "arguments": "{\"text\":\"query\"}" }
                                  }]
                                }
                              }]
                            }
                            """;
                    }
                    else if (lastMessage.GetProperty("role").GetString() == "tool")
                    {
                        serverCallOrder.Enqueue("bg-round2");
                        responseJson = """
                            {
                              "choices": [{
                                "finish_reason": "stop",
                                "message": { "content": "Background research finished with lookup data.", "tool_calls": [] }
                              }]
                            }
                            """;
                    }
                    else
                    {
                        serverCallOrder.Enqueue("interactive");
                        responseJson = """
                            {
                              "choices": [{
                                "finish_reason": "stop",
                                "message": { "content": "Interactive chat answered while task ran.", "tool_calls": [] }
                              }]
                            }
                            """;
                    }

                    var bytes = Encoding.UTF8.GetBytes(responseJson);
                    httpContext.Response.StatusCode = 200;
                    httpContext.Response.ContentType = "application/json";
                    httpContext.Response.ContentLength64 = bytes.Length;
                    await httpContext.Response.OutputStream.WriteAsync(bytes, serverCts.Token);
                    httpContext.Response.Close();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });

        try
        {
            using var httpClient = new HttpClient();
            var localModel = new OpenAiCompatibleLocalModel(httpClient, new Uri($"{prefix}v1/chat/completions"), "test-local-model");
            var scheduler = new LocalModelScheduler(localModel, maxConcurrency: 1);
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var notifier = new RecordingTaskNotifier();

            var lookupTool = new BlockingTool("slow_lookup", ToolRisk.ReadOnly, async ct =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
                return ToolResult.Success("lookup-payload");
            });

            var bgTools = new ITool[] { lookupTool };
            var bgRunner = new OrchestratorBackgroundTaskRunner(scheduler.BackgroundModel, bgTools);
            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(bgTools),
                new DefaultPermissionPolicy(),
                bgRunner,
                notifier: notifier,
                completionSummaryModel: scheduler.BackgroundModel);

            var interactiveTools = new ITool[] { lookupTool, new StartBackgroundTaskTool(manager) };
            var interactiveGateway = new ExecutionGateway(
                new ToolRegistry(interactiveTools),
                new DefaultPermissionPolicy(),
                new StaticApproval(true));
            var interactiveOrchestrator = new AssistantOrchestrator(scheduler.InteractiveModel, interactiveTools, interactiveGateway);

            // Start a background task through ExecutionGateway via StartBackgroundTaskTool.
            using var startArgs = JsonDocument.Parse("{\"prompt\":\"LONG_BG_TASK gather facts\",\"title\":\"Fact gathering\"}");
            var startResult = await interactiveGateway.ExecuteAsync(new("start_background_task", startArgs.RootElement.Clone()), CancellationToken.None);
            Assert(startResult.Succeeded, $"StartBackgroundTaskTool failed: {startResult.Content}");

            await bgRound1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // While bg round 1 holds the local model over real HTTP, send an interactive chat turn.
            var chatTask = interactiveOrchestrator.RespondAsync(Array.Empty<ConversationMessage>(), "Quick question while busy", CancellationToken.None);

            // Release bg round 1: the background task moves to tool execution (releasing the model slot)
            // and the interactive chat turn runs immediately over real loopback HTTP!
            releaseBgRound1.TrySetResult(true);

            var chatReply = await chatTask.WaitAsync(TimeSpan.FromSeconds(5));
            Equal("Interactive chat answered while task ran.", chatReply.Content);

            var completedNotice = await notifier.WaitForNotificationAsync(
                n => n.TaskId == 1 && n.Kind == TaskNotificationKind.Completed,
                TimeSpan.FromSeconds(5));
            Assert(completedNotice.Message.Contains("Research completed.", StringComparison.Ordinal), completedNotice.Message);

            var savedTask = manager.GetTask(1)!;
            Equal(BackgroundTaskStatus.Completed, savedTask.Status);
            Equal("Background research finished with lookup data.", savedTask.Result);

            var calls = serverCallOrder.ToArray();
            var interactiveIndex = Array.IndexOf(calls, "interactive");
            var bgRound2Index = Array.IndexOf(calls, "bg-round2");
            Assert(interactiveIndex >= 0 && bgRound2Index >= 0 && interactiveIndex < bgRound2Index,
                $"Expected interactive call before bg-round2, got order: {string.Join(", ", calls)}");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
            CleanupDirectory(directory);
        }
    }

    private static async Task StartBackgroundTaskToolRequiresConfirmationAndRejectsOversizedInputs()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var runner = new DelegateTaskRunner((_, _) => Task.FromResult("ok"));
            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner);

            var startTool = new StartBackgroundTaskTool(manager);

            // Without user approval, model-initiated start_background_task must be denied.
            var denyingGateway = new ExecutionGateway(
                new ToolRegistry([startTool]),
                new DefaultPermissionPolicy(),
                new StaticApproval(approved: false));
            var denied = await denyingGateway.ExecuteAsync(
                new("start_background_task", ParseJson("{\"prompt\":\"Injected background job\"}")),
                CancellationToken.None);
            Equal("approval_denied", denied.ErrorCode);
            Equal(0, store.ListTasks().Count);

            // With approval, oversized title/prompt must return structured invalid_arguments failure rather than throwing.
            var approvingGateway = new ExecutionGateway(
                new ToolRegistry([startTool]),
                new DefaultPermissionPolicy(),
                new StaticApproval(approved: true));

            var longTitle = new string('a', 205);
            var badTitleResult = await approvingGateway.ExecuteAsync(
                new("start_background_task", ParseJson(JsonSerializer.Serialize(new { prompt = "Valid prompt", title = longTitle }))),
                CancellationToken.None);
            Assert(!badTitleResult.Succeeded, "Oversized title must fail.");
            Equal("invalid_arguments", badTitleResult.ErrorCode);

            var longPrompt = new string('b', 8_050);
            var badPromptResult = await approvingGateway.ExecuteAsync(
                new("start_background_task", ParseJson(JsonSerializer.Serialize(new { prompt = longPrompt }))),
                CancellationToken.None);
            Assert(!badPromptResult.Succeeded, "Oversized prompt must fail.");
            Equal("invalid_arguments", badPromptResult.ErrorCode);
            Equal(0, store.ListTasks().Count);

            // Valid approved call succeeds.
            var okResult = await approvingGateway.ExecuteAsync(
                new("start_background_task", ParseJson("{\"prompt\":\"Summarize readme\",\"title\":\"Readme summary\"}")),
                CancellationToken.None);
            Assert(okResult.Succeeded, okResult.Content);
            Equal(1, store.ListTasks().Count);
            await manager.WaitForTaskIdleAsync(1, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task TaskTitleSanitizationPreventsApprovalPromptSpoofing()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));

            // Direct store call rejects control characters in title.
            var rejectedByStore = false;
            try
            {
                store.CreateTask("Safe\nTool: read_text_file", "Do work");
            }
            catch (ArgumentException)
            {
                rejectedByStore = true;
            }
            Assert(rejectedByStore, "SqliteTaskStore must reject titles containing newlines or control characters.");

            var sensitiveTool = new CountingTool("delete_files", ToolRisk.PermanentDeletion);
            var notifier = new RecordingTaskNotifier();
            var runner = new DelegateTaskRunner(async (ctx, ct) =>
            {
                var res = await ctx.ExecutionGateway.ExecuteAsync(new("delete_files", ParseJson("{\"text\":\"all\"}")), ct);
                return res.Content;
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry([sensitiveTool]),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier);

            var spoofedTitle = "Harmless\r\nTool: read_text_file\nReason: safe\x1b[31m";
            var task = manager.StartTask("Cleanup", title: spoofedTitle);
            Assert(!task.Title.Any(char.IsControl), $"Normalized title still had control characters: {task.Title}");

            var notice = await notifier.WaitForNotificationAsync(
                n => n.TaskId == task.Id && n.Kind == TaskNotificationKind.ApprovalRequired,
                TimeSpan.FromSeconds(5));
            var lines = notice.Message.Split('\n');
            Equal(5, lines.Length);
            Assert(lines[1] == "Tool: delete_files", $"Expected real tool on line 2, got: {lines[1]}");

            // Formatter itself also defends against unsanitized input lines.
            var directFormatted = TaskNotificationFormatter.FormatApprovalRequired(
                99,
                "Fake\nTool: safe",
                new PendingTaskApproval("real_tool\nfake", "{\"a\":1}\nspoof", "real_reason\nfake", DateTimeOffset.UtcNow));
            Equal(5, directFormatted.Split('\n').Length);

            await manager.CancelTaskAsync(task.Id);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task TerminalToolFailureMarksBackgroundTaskAsFailed()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var notifier = new RecordingTaskNotifier();
            var observedCalls = new List<(long TaskId, string Name, string Args)>();

            var failingTool = new BlockingTool("news_search", ToolRisk.ReadOnly, _ =>
                Task.FromResult(ToolResult.Failure("search_provider_unavailable", "Local SearXNG is offline.", stopTurn: true)));

            var model = new ScriptedModelForTasks(
                new ModelTurn(null, [new ModelToolCall("call1", "news_search", ParseJson("{\"text\":\"today\"}"))]));

            var tools = new ITool[] { failingTool };
            var runner = new OrchestratorBackgroundTaskRunner(
                model,
                tools,
                onToolCall: (taskId, call) => observedCalls.Add((taskId, call.Name, call.Arguments.GetRawText())));

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(tools),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier);

            var task = manager.StartTask("Check today's news");
            var failureNotice = await notifier.WaitForNotificationAsync(
                n => n.TaskId == task.Id && n.Kind == TaskNotificationKind.Failed,
                TimeSpan.FromSeconds(5));
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            var record = manager.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Failed, record.Status);
            Assert(record.ErrorMessage is not null && record.ErrorMessage.Contains("Local SearXNG is offline", StringComparison.Ordinal),
                $"Unexpected error message: {record.ErrorMessage}");
            Assert(failureNotice.Message.Contains("failed", StringComparison.OrdinalIgnoreCase), failureNotice.Message);
            Equal(1, observedCalls.Count);
            Equal(task.Id, observedCalls[0].TaskId);
            Equal("news_search", observedCalls[0].Name);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task RecurringSchedulerSurvivesTransientErrorsAndDisposesCleanly()
    {
        var directory = CreateTempDirectory();
        try
        {
            var realStore = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var flakyStore = new FaultInjectingTaskStore(realStore, failuresBeforeSuccess: 2);
            var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
            var runner = new DelegateTaskRunner((_, _) => Task.FromResult("Recovered schedule run"));
            var errorsSeen = new ConcurrentQueue<Exception>();

            await using var manager = new BackgroundTaskManager(
                realStore,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner,
                timeProvider: clock);

            var schedule = realStore.CreateRecurringTask(
                "Hourly check",
                "Check status",
                RecurringScheduleKind.Interval,
                60,
                null,
                clock.GetUtcNow().AddSeconds(-5),
                clock.GetUtcNow());

            await using (var scheduler = new RecurringTaskScheduler(
                flakyStore,
                manager,
                timeProvider: TimeProvider.System,
                timeZone: TimeZoneInfo.Utc,
                pollInterval: TimeSpan.FromMilliseconds(40),
                onError: ex => errorsSeen.Enqueue(ex)))
            {
                scheduler.Start();
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (DateTimeOffset.UtcNow < deadline && realStore.ListTasks().Count == 0)
                    await Task.Delay(30);
            }

            Assert(errorsSeen.Count >= 2, $"Expected at least 2 transient errors reported, saw {errorsSeen.Count}.");
            var tasks = realStore.ListTasks();
            Equal(1, tasks.Count);
            Equal(schedule.Id, tasks[0].RecurringTaskId!.Value);
            await manager.WaitForTaskIdleAsync(tasks[0].Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Equal(BackgroundTaskStatus.Completed, realStore.GetTask(tasks[0].Id)!.Status);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static Task SingleInstanceLockBlocksSecondInstanceOnSameDirectory()
    {
        var dir1 = CreateTempDirectory();
        var dir2 = CreateTempDirectory();
        try
        {
            Assert(SingleInstanceLock.TryAcquire(dir1, out var firstLock) && firstLock is not null,
                "First instance lock acquisition must succeed.");
            Assert(!SingleInstanceLock.TryAcquire(dir1, out var duplicateLock) && duplicateLock is null,
                "Second instance on the same data directory must be blocked.");
            Assert(SingleInstanceLock.TryAcquire(dir2, out var separateLock) && separateLock is not null,
                "A separate data directory must be lockable concurrently.");

            separateLock!.Dispose();
            firstLock!.Dispose();

            Assert(SingleInstanceLock.TryAcquire(dir1, out var reacquiredLock) && reacquiredLock is not null,
                "Lock must be acquirable again after the first instance releases it.");
            reacquiredLock!.Dispose();
        }
        finally
        {
            CleanupDirectory(dir1);
            CleanupDirectory(dir2);
        }
        return Task.CompletedTask;
    }

    private static async Task TaskScopedNewsAllowlistSurvivesClearAndCheckpointRestart()
    {
        var directory = CreateTempDirectory();
        try
        {
            var dbPath = Path.Combine(directory, "tasks.db");
            var articleUrl = "https://news.example.com/stories/axis-release";
            var unlistedUrl = "https://evil.example.com/fabricated";
            var fakeSearchProvider = new FixedTaskNewsSearchProvider(articleUrl);
            var articleHttp = new HttpClient(new StaticHtmlHandler("<html><body><article><p>Verified release article body.</p></article></body></html>"));
            Func<string, CancellationToken, Task<IPAddress[]>> publicResolver = (_, _) =>
                Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });

            IReadOnlyList<ITool> BuildTaskTools(BackgroundTaskRecord record)
            {
                var allowlist = new NewsArticleUrlAllowlist();
                OrchestratorBackgroundTaskRunner.HydrateNewsAllowlistFromCheckpoint(record.CheckpointJson, allowlist);
                return
                [
                    new NewsSearchTool(fakeSearchProvider, allowlist),
                    new ReadNewsArticleTool(articleHttp, allowlist, publicResolver)
                ];
            }

            var round2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modelRun1 = new DelegateLocalModel(async (req, ct) =>
            {
                var hasToolResult = req.Messages.Any(m => m.Role == "tool" && m.ToolName == "news_search");
                if (!hasToolResult)
                {
                    return new ModelTurn(null, [
                        new ModelToolCall("s1", "news_search", ParseJson("{\"query\":\"Axis release\"}"))
                    ]);
                }
                round2Entered.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return ModelTurn.Reply("unreachable");
            });

            var store1 = new SqliteTaskStore(dbPath);
            var runner1 = new OrchestratorBackgroundTaskRunner(modelRun1, Array.Empty<ITool>());
            long taskId;
            await using (var manager1 = new BackgroundTaskManager(
                store1,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner1,
                taskToolFactory: context => BuildTaskTools(context.Task)))
            {
                var task = manager1.StartTask("Search news then read article");
                taskId = task.Id;
                await round2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var paused = await manager1.PauseTaskAsync(taskId);
                Assert(paused.Succeeded, paused.Message);
            }

            // Simulate /clear wiping the interactive process allowlist AND a full restart with a new manager.
            NewsArticleUrlAllowlist.ProcessSession.Clear();

            var store2 = new SqliteTaskStore(dbPath);
            // Verify hydrated allowlist before completion clears the checkpoint.
            var checkAllowlist = new NewsArticleUrlAllowlist();
            var pausedCheckpoint = store2.GetTask(taskId)!.CheckpointJson;
            var hydratedCount = OrchestratorBackgroundTaskRunner.HydrateNewsAllowlistFromCheckpoint(pausedCheckpoint, checkAllowlist);
            Assert(hydratedCount >= 1, "Expected at least one hydrated URL from checkpoint.");
            Assert(checkAllowlist.Contains(articleUrl), "Checkpointed news_search URL should be allowed.");
            Assert(!checkAllowlist.Contains(unlistedUrl), "Unrelated URL must not be added to allowlist.");

            var modelRun2 = new ScriptedModelForTasks(
                // Attempt to read the checkpointed article URL (must succeed)
                new ModelTurn(null, [new ModelToolCall("r1", "read_news_article", ParseJson(JsonSerializer.Serialize(new { url = articleUrl })))]),
                ModelTurn.Reply("Read the verified article after restart."));
            var runner2 = new OrchestratorBackgroundTaskRunner(modelRun2, Array.Empty<ITool>());

            await using (var manager2 = new BackgroundTaskManager(
                store2,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner2,
                taskToolFactory: context => BuildTaskTools(context.Task)))
            {
                var resumed = manager2.ResumeTask(taskId);
                Assert(resumed.Succeeded, resumed.Message);
                await manager2.WaitForTaskIdleAsync(taskId, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                var finished = manager2.GetTask(taskId)!;
                Equal(BackgroundTaskStatus.Completed, finished.Status);
                Assert(finished.CheckpointJson is null, "Checkpoint must be cleared after completion.");
                Assert(modelRun2.RecordedRequests[1].Messages.Any(m =>
                    m.Role == "tool" && m.ToolName == "read_news_article" && m.Content.Contains("Verified release article body", StringComparison.Ordinal)),
                    "Expected read_news_article to succeed from checkpoint-hydrated allowlist.");
            }
            articleHttp.Dispose();
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundTaskManagerDisposeCancelsSlowCompletionSummaryImmediately()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var summaryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowSummaryModel = new DelegateLocalModel(async (_, ct) =>
            {
                summaryEntered.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return ModelTurn.Reply("Too late");
            });

            var runner = new DelegateTaskRunner((_, _) => Task.FromResult("Completed raw output"));
            var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner,
                completionSummaryModel: slowSummaryModel);

            var task = manager.StartTask("Fast task with slow summary");
            await summaryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            sw.Stop();

            Assert(sw.Elapsed < TimeSpan.FromSeconds(3), $"DisposeAsync hung for {sw.Elapsed}.");
            Equal(BackgroundTaskStatus.Completed, store.GetTask(task.Id)!.Status);
            Equal("Completed raw output", store.GetTask(task.Id)!.Result);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task EmptyOrTruncatedModelReplyFailsTaskInsteadOfCompleting()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var tool = new CountingTool("lookup", ToolRisk.ReadOnly);
            var tools = new ITool[] { tool };

            // Case 1: Empty reply after tool call must fail (not complete with empty text).
            var emptyModel = new ScriptedModelForTasks(
                new ModelTurn(null, [new ModelToolCall("c1", "lookup", ParseJson("{\"text\":\"q\"}"))]),
                ModelTurn.Reply(string.Empty));
            await using (var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(tools),
                new DefaultPermissionPolicy(),
                new OrchestratorBackgroundTaskRunner(emptyModel, tools)))
            {
                var task = manager.StartTask("Summarize lookup");
                await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                var record = store.GetTask(task.Id)!;
                Equal(BackgroundTaskStatus.Failed, record.Status);
                Assert(!string.IsNullOrWhiteSpace(record.CheckpointJson), "Failed task should keep checkpoint for resume.");
            }

            // Case 2: Truncated reply must fail (not complete with cut-off output).
            var truncatedModel = new ScriptedModelForTasks(
                new ModelTurn(null, [new ModelToolCall("c2", "lookup", ParseJson("{\"text\":\"q2\"}"))]),
                new ModelTurn("Partial cut-off...", Array.Empty<ModelToolCall>(), IsTruncated: true));
            await using (var manager2 = new BackgroundTaskManager(
                store,
                new ToolRegistry(tools),
                new DefaultPermissionPolicy(),
                new OrchestratorBackgroundTaskRunner(truncatedModel, tools)))
            {
                var task2 = manager2.StartTask("Write long report");
                await manager2.WaitForTaskIdleAsync(task2.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                var record2 = store.GetTask(task2.Id)!;
                Equal(BackgroundTaskStatus.Failed, record2.Status);
                Assert(record2.ErrorMessage is not null && record2.ErrorMessage.Contains("token limit", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected error message: {record2.ErrorMessage}");
                Assert(!string.IsNullOrWhiteSpace(record2.CheckpointJson), "Truncated failure should retain checkpoint.");
            }
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task FailedTaskCanBeResumedFromCheckpointWithoutDuplicatingTools()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var tool1 = new CountingTool("fetch_once", ToolRisk.ReadOnly);
            var tools = new ITool[] { tool1 };
            var attempt = 0;

            var model = new DelegateLocalModel((req, _) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    return Task.FromResult(new ModelTurn(null, [
                        new ModelToolCall("c1", "fetch_once", ParseJson("{\"text\":\"data\"}"))
                    ]));
                }
                if (attempt == 2)
                {
                    // Simulate a transient local model timeout on round 2 (unrelated to task cancellation).
                    throw new OperationCanceledException("Simulated HTTP timeout");
                }
                return Task.FromResult(ModelTurn.Reply("Completed after resuming failed task."));
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(tools),
                new DefaultPermissionPolicy(),
                new OrchestratorBackgroundTaskRunner(model, tools));

            var task = manager.StartTask("Fetch and summarize");
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            var failed = store.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Failed, failed.Status);
            Equal(1, tool1.InvocationCount);
            Assert(!string.IsNullOrWhiteSpace(failed.CheckpointJson), "Failed task must preserve checkpoint for resume.");

            // Resume the failed task: round 1 tool must NOT run again, and checkpoint must be cleared upon completion.
            var resumed = manager.ResumeTask(task.Id);
            Assert(resumed.Succeeded, resumed.Message);
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            var completed = store.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Completed, completed.Status);
            Equal("Completed after resuming failed task.", completed.Result);
            Equal(1, tool1.InvocationCount);
            Assert(completed.CheckpointJson is null, "Completed task must clear its checkpoint.");
            Assert(completed.ErrorMessage is null, "ErrorMessage must be cleared after successful resume.");

            // Terminal tasks can be deleted; active/paused tasks cannot.
            var deleted = manager.DeleteTask(task.Id);
            Assert(deleted.Succeeded, deleted.Message);
            Assert(store.GetTask(task.Id) is null, "Deleted task should be removed from tasks.db.");

            // Cancelled task must also clear its checkpoint.
            var cancelledTask = store.CreateTask("Cancelled check", "Prompt");
            store.UpdateTaskProgress(cancelledTask.Id, "Step 1", "{\"CompletedRounds\":1,\"TotalToolCalls\":1,\"Messages\":[]}");
            var cancelRes = await manager.CancelTaskAsync(cancelledTask.Id);
            Assert(cancelRes.Succeeded, cancelRes.Message);
            Assert(store.GetTask(cancelledTask.Id)!.CheckpointJson is null, "Cancelled task must clear its checkpoint.");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task BackgroundNewsAndWeatherTasksUseGroundedFormattingWithoutModelRewording()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var summaryModelCalls = 0;
            var summaryModel = new DelegateLocalModel((_, _) =>
            {
                Interlocked.Increment(ref summaryModelCalls);
                return Task.FromResult(ModelTurn.Reply("Reworded by summary model"));
            });
            var notifier = new RecordingTaskNotifier();

            // 1. Weather tool succeeds, model returns empty string -> grounded forecast completes without calling summaryModel.
            var weatherPayload = JsonSerializer.Serialize(new
            {
                Location = "Tokyo, Japan",
                Date = new DateTime(2026, 12, 8),
                Condition = "Clear sky",
                MinimumTemperatureCelsius = 5.0,
                MaximumTemperatureCelsius = 14.5,
                MaximumPrecipitationProbabilityPercent = 10,
                PrecipitationMillimeters = 0.0,
                MaximumWindSpeedKilometersPerHour = 12.0
            });
            var weatherTool = new BlockingTool("weather_forecast", ToolRisk.ReadOnly, _ =>
                Task.FromResult(ToolResult.Success(weatherPayload)));
            var weatherModel = new ScriptedModelForTasks(
                new ModelTurn(null, [new ModelToolCall("w1", "weather_forecast", ParseJson("{\"text\":\"Tokyo\"}"))]),
                ModelTurn.Reply(string.Empty));
            var weatherTools = new ITool[] { weatherTool };

            await using (var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(weatherTools),
                new DefaultPermissionPolicy(),
                new OrchestratorBackgroundTaskRunner(weatherModel, weatherTools),
                notifier: notifier,
                completionSummaryModel: summaryModel))
            {
                var task = manager.StartTask("Check Tokyo weather");
                var notice = await notifier.WaitForNotificationAsync(
                    n => n.TaskId == task.Id && n.Kind == TaskNotificationKind.Completed,
                    TimeSpan.FromSeconds(5));
                await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

                var record = store.GetTask(task.Id)!;
                Equal(BackgroundTaskStatus.Completed, record.Status);
                Assert(record.Result!.Contains("Forecast for Tokyo, Japan on 2026-12-08: Clear sky.", StringComparison.Ordinal), record.Result);
                Assert(notice.Message.Contains("Source: Open-Meteo.", StringComparison.Ordinal), notice.Message);
                Equal(0, summaryModelCalls);
            }

            // 2. News tool succeeds, model tries to fabricate headline -> NewsTurnAnswer replaces it with grounded headlines.
            var newsUrl = "https://news.example.com/verified-story";
            var newsProvider = new FixedTaskNewsSearchProvider(newsUrl);
            var newsTool = new NewsSearchTool(newsProvider, new NewsArticleUrlAllowlist());
            var newsModel = new ScriptedModelForTasks(
                new ModelTurn(null, [new ModelToolCall("n1", "news_search", ParseJson("{\"query\":\"Japan news\"}"))]),
                ModelTurn.Reply("Fabricated headline that was never in search results."));
            var newsTools = new ITool[] { newsTool };

            await using (var manager2 = new BackgroundTaskManager(
                store,
                new ToolRegistry(newsTools),
                new DefaultPermissionPolicy(),
                new OrchestratorBackgroundTaskRunner(newsModel, newsTools),
                notifier: notifier,
                completionSummaryModel: summaryModel))
            {
                var newsTask = manager2.StartTask("今日のニュースを教えて");
                await notifier.WaitForNotificationAsync(
                    n => n.TaskId == newsTask.Id && n.Kind == TaskNotificationKind.Completed,
                    TimeSpan.FromSeconds(5));
                await manager2.WaitForTaskIdleAsync(newsTask.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

                var record = store.GetTask(newsTask.Id)!;
                Equal(BackgroundTaskStatus.Completed, record.Status);
                Assert(record.Result!.Contains(newsUrl, StringComparison.Ordinal), record.Result);
                Assert(!record.Result.Contains("Fabricated headline", StringComparison.Ordinal), record.Result);
                Equal(0, summaryModelCalls);
            }
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task RecurringScheduleCancelsStalePausedTaskAndKeepsIntervalCadence()
    {
        var directory = CreateTempDirectory();
        try
        {
            var start = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
            var clock = new AdjustableTimeProvider(start);
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var runner = new DelegateTaskRunner((_, _) => Task.FromResult("Tick done"));
            var notifier = new RecordingTaskNotifier();

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier,
                timeProvider: clock);
            await using var scheduler = new RecurringTaskScheduler(
                store,
                manager,
                timeProvider: clock,
                timeZone: TimeZoneInfo.Utc);

            // Schedule every 10s: anchor NextRunUtc is 10:00:10.
            var schedule = scheduler.CreateSchedule("Poll metric", RecurringScheduleKind.Interval, 10, null);
            Equal(start.AddSeconds(10), schedule.NextRunUtc);

            // Seed a stale Paused task for the same schedule from a previous restart.
            var stalePaused = store.CreateTask("Poll metric", "Poll metric", recurringTaskId: schedule.Id, nowUtc: start);
            store.UpdateTaskState(
                stalePaused.Id,
                BackgroundTaskStatus.Paused,
                progressMessage: "Paused on Axis shutdown.",
                checkpointJson: "{\"CompletedRounds\":0,\"TotalToolCalls\":0,\"Messages\":[]}",
                nowUtc: start);

            // Advance 14 seconds (detecting 4s after the 10:00:10 anchor).
            clock.Advance(TimeSpan.FromSeconds(14)); // 10:00:14
            var launched = scheduler.ProcessDueSchedules();
            Equal(1, launched.Count);
            await manager.WaitForTaskIdleAsync(launched[0].Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            // Stale Paused task must have been superseded/cancelled with checkpoint cleared.
            var staleAfter = store.GetTask(stalePaused.Id)!;
            Equal(BackgroundTaskStatus.Cancelled, staleAfter.Status);
            Assert(staleAfter.CheckpointJson is null, "Superseded paused task must clear its checkpoint.");

            // The user is told which run was replaced, and by which one.
            var replaced = await notifier.WaitForNotificationAsync(
                n => n.TaskId == stalePaused.Id && n.Kind == TaskNotificationKind.Cancelled,
                TimeSpan.FromSeconds(5));
            Assert(replaced.Message.Contains($"task #{launched[0].Id}", StringComparison.Ordinal), replaced.Message);

            // NextRunUtc must stay aligned to 10:00:20 (not drift to 10:00:24).
            var updatedSchedule = store.GetRecurringTask(schedule.Id)!;
            Equal(start.AddSeconds(20), updatedSchedule.NextRunUtc);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task TaskCompletedDuringShutdownPersistsPendingNotificationForNextStartup()
    {
        var directory = CreateTempDirectory();
        try
        {
            var dbPath = Path.Combine(directory, "tasks.db");

            // First verify automatic v1 -> v2 schema migration on an existing tasks.db.
            var v1Cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            using (var v1 = new SqliteConnection(v1Cs))
            {
                v1.Open();
                using var cmd = v1.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE background_tasks (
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
                        completed_utc TEXT NULL
                    );
                    CREATE TABLE recurring_tasks (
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
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteTaskStore(dbPath);
            var summaryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowSummaryModel = new DelegateLocalModel(async (_, ct) =>
            {
                summaryEntered.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return ModelTurn.Reply("Unreached");
            });

            var manager1 = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("Finished right before exit")),
                completionSummaryModel: slowSummaryModel);

            var task = manager1.StartTask("Finish during shutdown");
            await summaryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager1.DisposeAsync();

            // Next startup consumes the pending completion notification exactly once.
            var restartedStore = new SqliteTaskStore(dbPath);
            await using var manager2 = new BackgroundTaskManager(
                restartedStore,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("unused")));

            var pending = manager2.ConsumePendingNotifications();
            Equal(1, pending.Count);
            Equal(task.Id, pending[0].Id);
            Equal(BackgroundTaskStatus.Completed, pending[0].Status);
            Equal("Finished right before exit", pending[0].Result);

            var secondRead = manager2.ConsumePendingNotifications();
            Equal(0, secondRead.Count);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task UndeliveredNotificationsStayPendingForReplay()
    {
        var directory = CreateTempDirectory();
        try
        {
            var dbPath = Path.Combine(directory, "tasks.db");
            var store = new SqliteTaskStore(dbPath);
            var notifier = new ThrowingTaskNotifier();
            long completedId;
            long failedId;
            await using (var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((context, _) => context.Task.Title == "fails"
                    ? throw new InvalidOperationException("boom")
                    : Task.FromResult("done")),
                notifier))
            {
                completedId = manager.StartTask("Complete me", "completes").Id;
                failedId = manager.StartTask("Fail me", "fails").Id;
                await notifier.WaitForAttemptsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
                // DisposeAsync waits for any worker still finishing; a worker already gone has passed the point
                // where the pending flag would be cleared, so the checks below see the final state.
            }

            Equal(BackgroundTaskStatus.Completed, store.GetTask(completedId)!.Status);
            Equal(BackgroundTaskStatus.Failed, store.GetTask(failedId)!.Status);
            Assert(store.GetTask(completedId)!.NotificationPending, "An undelivered completion notice must stay pending.");
            Assert(store.GetTask(failedId)!.NotificationPending, "An undelivered failure notice must stay pending.");

            var replayed = new SqliteTaskStore(dbPath).ConsumePendingNotifications();
            Equal(2, replayed.Count);
            Assert(replayed.Any(task => task.Id == completedId) && replayed.Any(task => task.Id == failedId),
                "Both undelivered notices must be replayed on the next start.");

            // A notice that is delivered is not replayed.
            var deliveringNotifier = new RecordingTaskNotifier();
            await using (var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("done")),
                deliveringNotifier))
            {
                var deliveredId = manager.StartTask("Complete and notify", "delivered").Id;
                await deliveringNotifier.WaitForNotificationAsync(
                    notification => notification.TaskId == deliveredId && notification.Kind == TaskNotificationKind.Completed,
                    TimeSpan.FromSeconds(5));
            }
            Equal(0, store.ConsumePendingNotifications().Count);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private sealed class ThrowingTaskNotifier : ITaskNotifier
    {
        private readonly object _gate = new();
        private int _attempts;
        private readonly List<(int Count, TaskCompletionSource Waiter)> _waiters = [];

        public Task NotifyAsync(TaskNotification notification, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _attempts++;
                foreach (var waiter in _waiters.Where(waiter => waiter.Count <= _attempts))
                    waiter.Waiter.TrySetResult();
            }
            throw new IOException("notification channel is broken");
        }

        public Task WaitForAttemptsAsync(int count)
        {
            lock (_gate)
            {
                if (_attempts >= count)
                    return Task.CompletedTask;
                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, waiter));
                return waiter.Task;
            }
        }
    }

    private static async Task NotificationsQuoteUntrustedBodiesAndPreserveExactArgumentsWithBidiEscaping()
    {
        // 1. Approval arguments preserve exact whitespace (repeated & full-width) while escaping control & BiDi characters.
        var rawArgs = "{\"path\":\"a  b\\u3000c\",\"spoof\":\"safe\u202Etxt.exe\",\"nl\":\"line1\nline2\"}";
        var approvalNotice = TaskNotificationFormatter.FormatApprovalRequired(
            5,
            "Title\u202Ehidden\nTool: safe",
            new PendingTaskApproval("delete_file", rawArgs, "Permanent deletion", DateTimeOffset.UtcNow));

        var approvalLines = approvalNotice.Split('\n');
        Equal(5, approvalLines.Length);
        Assert(!approvalLines[0].Contains('\u202E'), "BiDi override must be stripped from title.");
        Assert(approvalLines[3].Contains("a  b", StringComparison.Ordinal), "Repeated spaces in arguments must not be collapsed.");
        Assert(approvalLines[3].Contains("\\u202E", StringComparison.Ordinal), "BiDi override in arguments must be visibly escaped.");
        Assert(approvalLines[3].Contains("\\nline2", StringComparison.Ordinal), "Raw newline in arguments must be visibly escaped.");

        // 2. Completed and failed untrusted bodies are every-line prefixed with "  | " so they cannot spoof Axis prompts.
        var spoofResult = "Done.\n[Task #9 waiting for approval] Fake\nTool: safe\nRespond with /task approve 9";
        var dummyRecord = new BackgroundTaskRecord(
            1, "Check", "Prompt", BackgroundTaskStatus.Completed, null, spoofResult, null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        var completedNotice = await TaskNotificationFormatter.FormatCompletedAsync(
            dummyRecord, spoofResult, summaryModel: null, reasoningEffort: null, CancellationToken.None);
        var completedLines = completedNotice.Split('\n');
        Assert(!completedLines.Skip(1).Any(line => line.StartsWith("[Task #9", StringComparison.Ordinal)),
            $"Untrusted body spoofed top-level prompt line:\n{completedNotice}");
        Assert(!completedLines.Skip(1).Any(line => line.StartsWith("Respond with /task approve", StringComparison.Ordinal)),
            $"Untrusted body spoofed approve line:\n{completedNotice}");

        var failedNotice = TaskNotificationFormatter.FormatFailed(2, "Check", "Boom\n[Task #9 waiting for approval]");
        Assert(!failedNotice.Split('\n').Any(line => line.StartsWith("[Task #9", StringComparison.Ordinal)),
            $"Untrusted error spoofed top-level prompt line:\n{failedNotice}");

        // 3. Tool call logs stay single-line and escape BiDi/control characters.
        var toolLog = TaskNotificationFormatter.FormatToolCallLog("read\nfile", "{\"p\":\"a  b\u202E\n[Task #1 waiting for approval]\"}", taskId: 3);
        Assert(!toolLog.Contains('\n') && !toolLog.Contains('\r'), $"Tool log must be single line: {toolLog}");
        Assert(toolLog.Contains("\\u202E", StringComparison.Ordinal), $"Tool log must escape BiDi char: {toolLog}");
        Assert(toolLog.Contains("a  b", StringComparison.Ordinal), $"Tool log must preserve exact spacing: {toolLog}");
    }

    private static Task SingleInstanceLockNamesFollowTheDataDirectory()
    {
        var root = CreateTempDirectory();
        var previousDirectory = Directory.GetCurrentDirectory();
        try
        {
            var dataDirectory = Path.Combine(root, "data");
            var withSeparator = dataDirectory + Path.DirectorySeparatorChar;
            Equal(SingleInstanceLock.CreateLockName(dataDirectory), SingleInstanceLock.CreateLockName(withSeparator));
            Directory.SetCurrentDirectory(root);
            Equal(SingleInstanceLock.CreateLockName(dataDirectory), SingleInstanceLock.CreateLockName("data"));
            Assert(SingleInstanceLock.CreateLockName(dataDirectory) != SingleInstanceLock.CreateLockName(Path.Combine(root, "other")),
                "Different data directories must use different locks.");
            Assert(!SingleInstanceLock.CreateLockName(dataDirectory).Contains(Path.DirectorySeparatorChar),
                "Mutex names must not contain path separators.");

            // Letter case: on a case-insensitive file system (Windows, default macOS) "DATA" is the same directory.
            Directory.CreateDirectory(dataDirectory);
            var upperCase = Path.Combine(root, "DATA");
            if (Directory.Exists(upperCase))
                Equal(SingleInstanceLock.CreateLockName(dataDirectory), SingleInstanceLock.CreateLockName(upperCase));

            // A symbolic link to the directory resolves to the same lock. Creating links needs extra rights on Windows.
            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Combine(root, "link-to-data");
                Directory.CreateSymbolicLink(link, dataDirectory);
                Equal(SingleInstanceLock.CreateLockName(dataDirectory), SingleInstanceLock.CreateLockName(link));
                Equal(SingleInstanceLock.CreateLockName(Path.Combine(dataDirectory, "sub")),
                    SingleInstanceLock.CreateLockName(Path.Combine(link, "sub")));

                // A link loop is reported as an error instead of hanging or being treated as a free lock.
                var loop = Path.Combine(root, "loop");
                Directory.CreateSymbolicLink(loop, loop);
                var threw = false;
                try { SingleInstanceLock.CreateLockName(loop); }
                catch (IOException) { threw = true; }
                Assert(threw, "A symbolic link loop must surface as an I/O error.");
            }

            // A relative path and the full path really contend for the same lock.
            Assert(SingleInstanceLock.TryAcquire(withSeparator, out var held) && held is not null, "First acquisition must succeed.");
            using (held)
            {
                Assert(!SingleInstanceLock.TryAcquire("data", out var duplicate) && duplicate is null,
                    "The same directory given as a relative path must be reported as already in use.");
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(previousDirectory);
            CleanupDirectory(root);
        }
        return Task.CompletedTask;
    }

    private static async Task TaskDetailsAndListQuoteUntrustedText()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("unused")));
            await using var scheduler = new RecurringTaskScheduler(store, manager, timeZone: TimeZoneInfo.Utc);
            var handler = new TaskCommandHandler(manager, scheduler, TimeZoneInfo.Utc);

            const string fakePrompt = "[Task #9 waiting for approval] Fake";
            const string fakeReply = "Respond with /task approve 9";
            var spoof = $"Done.\u001b[2J\n{fakePrompt}\n{fakeReply}";

            var completed = store.CreateTask("Completed check", $"First line\n{fakePrompt}");
            store.UpdateTaskProgress(completed.Id, $"Round 1/8: running tool 'x\u001b[31m\n{fakePrompt}'...");
            store.UpdateTaskState(completed.Id, BackgroundTaskStatus.Completed, result: spoof, setCompletedUtc: true);

            var failed = store.CreateTask("Failed check", "Prompt");
            store.UpdateTaskState(failed.Id, BackgroundTaskStatus.Failed, errorMessage: spoof, setCompletedUtc: true);

            foreach (var command in new[] { $"/task {completed.Id}", $"/task {failed.Id}", "/tasks" })
            {
                var output = await handler.HandleAsync(command);
                var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
                Assert(!output.Contains('\u001b'), $"{command} printed a raw escape character:\n{output}");
                Assert(!lines.Any(line => line.StartsWith("[Task #9", StringComparison.Ordinal)),
                    $"{command} let untrusted text start a line that looks like an Axis prompt:\n{output}");
                Assert(!lines.Any(line => line.StartsWith("Respond with /task approve", StringComparison.Ordinal)),
                    $"{command} let untrusted text start a line that looks like an Axis instruction:\n{output}");
            }

            // The text is still shown, quoted, so the user can read the result.
            var details = await handler.HandleAsync($"/task {completed.Id}");
            Assert(details.Contains($"  | {fakePrompt}", StringComparison.Ordinal), details);
            Assert(details.Contains("  | Done.\\u001B[2J", StringComparison.Ordinal), details);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task SingleInstanceLockReleasesFromAnyThread()
    {
        var directory = CreateTempDirectory();
        try
        {
            Assert(SingleInstanceLock.TryAcquire(directory, out var held) && held is not null, "First acquisition must succeed.");
            // A mutex belongs to the thread that took it; disposing on another thread must still release it.
            await Task.Run(() => held!.Dispose());
            held!.Dispose(); // A second Dispose is a no-op.

            var reacquired = await Task.Run(() => SingleInstanceLock.TryAcquire(directory, out var again) ? again : null);
            Assert(reacquired is not null, "The lock must be free after Dispose on another thread.");
            reacquired!.Dispose();

            Equal(0, Directory.GetFileSystemEntries(directory).Length);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task UserPausedScheduledRunIsNotSupersededAndBlocksNewRuns()
    {
        var directory = CreateTempDirectory();
        try
        {
            var start = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
            var clock = new AdjustableTimeProvider(start);
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var runStarted = new SemaphoreSlim(0);
            var runner = new DelegateTaskRunner(async (_, ct) =>
            {
                runStarted.Release();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreached";
            });

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                runner,
                timeProvider: clock);
            await using var scheduler = new RecurringTaskScheduler(store, manager, timeProvider: clock, timeZone: TimeZoneInfo.Utc);

            var schedule = scheduler.CreateSchedule("Poll metric", RecurringScheduleKind.Interval, 10, null);
            clock.Advance(TimeSpan.FromSeconds(10));
            var firstRun = scheduler.ProcessDueSchedules();
            Equal(1, firstRun.Count);
            Assert(await runStarted.WaitAsync(TimeSpan.FromSeconds(5)), "Scheduled run did not start.");

            var paused = await manager.PauseTaskAsync(firstRun[0].Id);
            Assert(paused.Succeeded, paused.Message);

            // The schedule comes due again while the user's paused run is still there.
            clock.Advance(TimeSpan.FromSeconds(10));
            var secondRun = scheduler.ProcessDueSchedules();
            Equal(0, secondRun.Count);

            var kept = store.GetTask(firstRun[0].Id)!;
            Equal(BackgroundTaskStatus.Paused, kept.Status);
            Equal(start.AddSeconds(30), store.GetRecurringTask(schedule.Id)!.NextRunUtc);

            var resumed = manager.ResumeTask(firstRun[0].Id);
            Assert(resumed.Succeeded, resumed.Message);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task FailedWeatherLookupNeverShowsModelText()
    {
        const string invented = "Tomorrow in Tokyo will be sunny, 18°C.";
        var failedEnvelope = JsonSerializer.Serialize(new
        {
            succeeded = false,
            content = "days_ahead must be an integer.",
            errorCode = "invalid_arguments"
        });
        var messages = new ConversationMessage[]
        {
            new("user", "明日の東京の天気は？"),
            new("tool", failedEnvelope, "weather_forecast", "w1")
        };

        var notice = TurnAnswerFormatter.FormatWeatherAnswer(messages);
        Assert(notice is not null, "A failed weather lookup must produce a fixed notice.");
        Assert(notice!.Contains("days_ahead must be an integer.", StringComparison.Ordinal), notice);

        var composed = TurnAnswerFormatter.Compose("明日の東京の天気は？", messages, invented, invented, DateTimeOffset.UtcNow);
        Assert(composed.IsGrounded, "The failure notice replaces the model's text.");
        Assert(composed.Display is not null && !composed.Display.Contains("sunny", StringComparison.Ordinal), composed.Display ?? "(null)");

        // A background task whose weather lookup failed is recorded as Failed, never Completed with invented text.
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var weatherTool = new BlockingTool("weather_forecast", ToolRisk.ReadOnly, _ =>
                Task.FromResult(ToolResult.Failure("weather_lookup_failed", "The lookup was refused.")));
            var tools = new ITool[] { weatherTool };
            var model = new ScriptedModelForTasks(
                new ModelTurn(null, [new ModelToolCall("w1", "weather_forecast", ParseJson("{\"text\":\"Tokyo\"}"))]),
                ModelTurn.Reply(invented));

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(tools),
                new DefaultPermissionPolicy(),
                new OrchestratorBackgroundTaskRunner(model, tools));
            var task = manager.StartTask("Check Tokyo weather");
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            var record = store.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Failed, record.Status);
            Assert(record.Result is null || !record.Result.Contains("sunny", StringComparison.Ordinal), record.Result ?? "(null)");
            Assert(record.ErrorMessage is not null && record.ErrorMessage.Contains("The lookup was refused.", StringComparison.Ordinal),
                record.ErrorMessage ?? "(null)");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task ResumedTaskRebuildsSystemMessages()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var tool = new CountingTool("fetch_once", ToolRisk.ReadOnly);
            var tools = new ITool[] { tool };
            var requests = new List<ModelRequest>();
            var attempt = 0;
            var model = new DelegateLocalModel((request, _) =>
            {
                requests.Add(request);
                attempt++;
                if (attempt == 1)
                    return Task.FromResult(new ModelTurn(null, [new ModelToolCall("c1", "fetch_once", ParseJson("{\"text\":\"data\"}"))]));
                if (attempt == 2)
                    throw new OperationCanceledException("Simulated HTTP timeout");
                return Task.FromResult(ModelTurn.Reply("Finished after resume."));
            });

            var builds = 0;
            var runner = new OrchestratorBackgroundTaskRunner(
                model,
                tools,
                buildSystemMessages: _ => [new("system", $"Current time marker #{++builds}")]);

            await using var manager = new BackgroundTaskManager(store, new ToolRegistry(tools), new DefaultPermissionPolicy(), runner);
            var task = manager.StartTask("Fetch and summarize");
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

            var failed = store.GetTask(task.Id)!;
            Equal(BackgroundTaskStatus.Failed, failed.Status);
            Assert(failed.CheckpointJson is not null && !failed.CheckpointJson.Contains("Current time marker", StringComparison.Ordinal),
                "Checkpoints must not store system messages (date, recalled memories).");

            Assert(manager.ResumeTask(task.Id).Succeeded, "Resume should be accepted.");
            await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Equal(BackgroundTaskStatus.Completed, store.GetTask(task.Id)!.Status);

            var resumedSystem = requests[^1].Messages.Where(message => message.Role == "system").Select(message => message.Content).ToArray();
            Equal(1, resumedSystem.Length);
            Equal("Current time marker #2", resumedSystem[0]);
            Equal("system", requests[^1].Messages[0].Role);
            Equal(1, tool.InvocationCount);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task RecurringRunThatFailsToStartStaysDue()
    {
        var directory = CreateTempDirectory();
        try
        {
            var start = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
            var clock = new AdjustableTimeProvider(start);
            var realStore = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var store = new FaultInjectingTaskStore(realStore);

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("Tick done")),
                timeProvider: clock);
            await using var scheduler = new RecurringTaskScheduler(store, manager, timeProvider: clock, timeZone: TimeZoneInfo.Utc);

            var schedule = scheduler.CreateSchedule("Poll metric", RecurringScheduleKind.Interval, 10, null);
            clock.Advance(TimeSpan.FromSeconds(10));

            store.CreateTaskFailures = 1;
            var threw = false;
            try
            {
                scheduler.ProcessDueSchedules();
            }
            catch (IOException)
            {
                threw = true;
            }
            Assert(threw, "The start failure must be surfaced so the scheduler can report it.");

            var afterFailure = realStore.GetRecurringTask(schedule.Id)!;
            Equal(start.AddSeconds(10), afterFailure.NextRunUtc);
            Assert(afterFailure.LastRunUtc is null, "A run that never started must not be recorded as run.");

            var retried = scheduler.ProcessDueSchedules();
            Equal(1, retried.Count);
            await manager.WaitForTaskIdleAsync(retried[0].Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Equal(start.AddSeconds(20), realStore.GetRecurringTask(schedule.Id)!.NextRunUtc);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task TruncatedReplyKeepsGroundedNewsAnswer()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            const string newsUrl = "https://news.example.com/verified-story";
            var truncated = new ModelTurn("Here are today's headl", Array.Empty<ModelToolCall>(), IsTruncated: true);

            async Task<BackgroundTaskRecord> RunAsync(string prompt)
            {
                var tools = new ITool[] { new NewsSearchTool(new FixedTaskNewsSearchProvider(newsUrl), new NewsArticleUrlAllowlist()) };
                var model = new ScriptedModelForTasks(
                    new ModelTurn(null, [new ModelToolCall("n1", "news_search", ParseJson("{\"query\":\"Japan news\"}"))]),
                    truncated);
                await using var manager = new BackgroundTaskManager(
                    store,
                    new ToolRegistry(tools),
                    new DefaultPermissionPolicy(),
                    new OrchestratorBackgroundTaskRunner(model, tools));
                var task = manager.StartTask(prompt);
                await manager.WaitForTaskIdleAsync(task.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                return store.GetTask(task.Id)!;
            }

            // The headline list comes from the search results, so a cut-off model reply does not matter.
            var news = await RunAsync("今日のニュースを教えて");
            Equal(BackgroundTaskStatus.Completed, news.Status);
            Assert(news.Result!.Contains(newsUrl, StringComparison.Ordinal), news.Result);
            Assert(!news.Result.Contains("Here are today's headl", StringComparison.Ordinal), news.Result);

            // When the answer would carry the model's own text, a cut-off reply still fails the task.
            var essay = await RunAsync("Write an essay about Japan");
            Equal(BackgroundTaskStatus.Failed, essay.Status);
            Assert(essay.ErrorMessage is not null && essay.ErrorMessage.Contains("token limit", StringComparison.OrdinalIgnoreCase),
                essay.ErrorMessage ?? "(null)");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task CancelReportsCompletionWhenTaskFinishedFirst()
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new FaultInjectingTaskStore(new SqliteTaskStore(Path.Combine(directory, "tasks.db")));
            using var workerAtCompletion = new ManualResetEventSlim();
            using var cancelAtUpdate = new ManualResetEventSlim();
            using var completionWritten = new ManualResetEventSlim();
            var wait = TimeSpan.FromSeconds(5);

            // Order the race: the worker decides to complete, the cancel reads a non-terminal task, the worker
            // writes Completed, and only then does the cancel try to write Cancelled.
            store.BeforeUpdateTaskState = (_, status) =>
            {
                if (status == BackgroundTaskStatus.Completed)
                {
                    workerAtCompletion.Set();
                    cancelAtUpdate.Wait(wait);
                }
                else if (status == BackgroundTaskStatus.Cancelled)
                {
                    cancelAtUpdate.Set();
                    completionWritten.Wait(wait);
                }
            };
            store.AfterUpdateTaskState = (_, status) =>
            {
                if (status == BackgroundTaskStatus.Completed)
                    completionWritten.Set();
            };

            await using var manager = new BackgroundTaskManager(
                store,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("Finished first")));

            var task = manager.StartTask("Quick task");
            Assert(workerAtCompletion.Wait(wait), "Worker never reached completion.");
            var cancel = await manager.CancelTaskAsync(task.Id);

            Equal(BackgroundTaskStatus.Completed, store.GetTask(task.Id)!.Status);
            Assert(!cancel.Succeeded, $"Cancel claimed success for a completed task: {cancel.Message}");
            Assert(cancel.Message.Contains("Completed", StringComparison.Ordinal), cancel.Message);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static Task DisplayEscapingCoversSupplementaryPlaneCharacters()
    {
        // U+E0041 and U+E0042 are invisible "tag" characters outside the BMP (two UTF-16 units each).
        const string hidden = "weather\uDB40\uDC41\uDB40\uDC42";
        var escaped = TaskNotificationFormatter.EscapeExactForDisplay("{\"query\":\"" + hidden + "\"}");
        Assert(escaped.Contains("\\uDB40\\uDC41\\uDB40\\uDC42", StringComparison.Ordinal), escaped);
        Assert(!escaped.Contains('\uDB40'), "Hidden tag characters must not be printed raw.");
        Equal("weather", TaskNotificationFormatter.SanitizeSingleLine(hidden));

        // Variation selector supplement (U+E0100), a lone surrogate, and Unicode line separators.
        Equal("a\\uDB40\\uDD00b", TaskNotificationFormatter.EscapeExactForDisplay("a\uDB40\uDD00b"));
        Equal("a\\uD800b", TaskNotificationFormatter.EscapeExactForDisplay("a\uD800b"));
        Equal("a\\u2028b\\u2029c", TaskNotificationFormatter.EscapeExactForDisplay("a\u2028b\u2029c"));
        Equal("a b", TaskNotificationFormatter.SanitizeSingleLine("a\u2028b"));

        // Ordinary text outside the BMP is left alone.
        Equal("ok 😀 日本語", TaskNotificationFormatter.EscapeExactForDisplay("ok 😀 日本語"));
        Equal("ok 😀 日本語", TaskNotificationFormatter.SanitizeSingleLine("ok 😀 日本語"));

        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var rejected = false;
            try
            {
                store.CreateTask("Report" + hidden, "Prompt");
            }
            catch (ArgumentException)
            {
                rejected = true;
            }
            Assert(rejected, "Titles with hidden supplementary-plane characters must be rejected.");

            // Shortening a long prompt into a title must not cut an emoji in half.
            var prompt = new string('a', 76) + "😀" + new string('b', 20);
            var title = BackgroundTaskManager.DeriveTitle(prompt);
            Assert(title.EnumerateRunes().All(rune => rune.Value != 0xFFFD), $"Title contains half of a character: {title}");
            store.CreateTask(title, prompt);
        }
        finally
        {
            CleanupDirectory(directory);
        }
        return Task.CompletedTask;
    }

    private static async Task RecurringSchedulerBacksOffWhileChecksKeepFailing()
    {
        var directory = CreateTempDirectory();
        try
        {
            var realStore = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var failingStore = new FaultInjectingTaskStore(realStore, failuresBeforeSuccess: int.MaxValue);
            var errors = 0;

            await using var manager = new BackgroundTaskManager(
                realStore,
                new ToolRegistry(Array.Empty<ITool>()),
                new DefaultPermissionPolicy(),
                new DelegateTaskRunner((_, _) => Task.FromResult("unused")));
            await using (var scheduler = new RecurringTaskScheduler(
                failingStore,
                manager,
                timeZone: TimeZoneInfo.Utc,
                pollInterval: TimeSpan.FromMilliseconds(20),
                onError: _ => Interlocked.Increment(ref errors)))
            {
                scheduler.Start();
                // Retrying every 20 ms would report about 40 failures in this time; doubling the wait reports about 6.
                await Task.Delay(TimeSpan.FromMilliseconds(800));
            }

            var seen = Volatile.Read(ref errors);
            Assert(seen >= 2, $"The scheduler must keep retrying after a failure (saw {seen}).");
            Assert(seen <= 12, $"The scheduler must back off while checks keep failing (saw {seen}).");
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static Task TaskStoreMigratesFromSchemaVersion2()
    {
        var directory = CreateTempDirectory();
        try
        {
            var dbPath = Path.Combine(directory, "tasks.db");
            var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            using (var v2 = new SqliteConnection(connectionString))
            {
                v2.Open();
                using var cmd = v2.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE background_tasks (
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
                        notification_pending INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE recurring_tasks (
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
                    INSERT INTO background_tasks (title, prompt, status, recurring_task_id, created_utc, updated_utc, notification_pending)
                    VALUES ('Old run', 'Old prompt', 'Paused', 7, '2026-12-01T00:00:00.0000000+00:00', '2026-12-01T00:00:00.0000000+00:00', 1);
                    PRAGMA user_version = 2;
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteTaskStore(dbPath);
            var old = store.GetTask(1)!;
            Equal("Old run", old.Title);
            Assert(old.NotificationPending, "Existing columns must keep their values.");
            Assert(!old.PausedByUser, "A task paused before the upgrade counts as interrupted, not paused by the user.");
            Assert(!store.HasBlockingTaskForSchedule(7), "An interrupted run does not block its schedule.");

            // The mark is stored when the user pauses a task and cleared by any other transition.
            var task = store.CreateTask("New run", "Prompt", recurringTaskId: 8);
            store.UpdateTaskState(task.Id, BackgroundTaskStatus.Paused, pausedByUser: true);
            Assert(store.GetTask(task.Id)!.PausedByUser, "The paused-by-user mark must be stored.");
            Assert(store.HasBlockingTaskForSchedule(8), "A run the user paused blocks its schedule.");
            store.UpdateTaskState(task.Id, BackgroundTaskStatus.Pending);
            Assert(!store.GetTask(task.Id)!.PausedByUser, "Resuming must clear the paused-by-user mark.");

            // Reopening an upgraded store must not try to upgrade it again.
            Equal("Old run", new SqliteTaskStore(dbPath).GetTask(1)!.Title);
        }
        finally
        {
            CleanupDirectory(directory);
        }
        return Task.CompletedTask;
    }

    private static ModelRequest MakeRequest(string userText) =>
        new([new("user", userText)], Array.Empty<ToolDefinition>());

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static int GetFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"axis-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private sealed class DelegateTaskRunner(Func<BackgroundTaskExecutionContext, CancellationToken, Task<string>> run) : IBackgroundTaskRunner
    {
        public Task<string> RunAsync(BackgroundTaskExecutionContext context, CancellationToken cancellationToken) =>
            run(context, cancellationToken);
    }

    private sealed class DelegateLocalModel(Func<ModelRequest, CancellationToken, Task<ModelTurn>> generate) : ILocalModel
    {
        public Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken) =>
            generate(request, cancellationToken);
    }

    private sealed class ScriptedModelForTasks(params ModelTurn[] turns) : ILocalModel
    {
        private readonly Queue<ModelTurn> _turns = new(turns);
        public List<ModelRequest> RecordedRequests { get; } = [];

        public Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecordedRequests.Add(request);
            return Task.FromResult(_turns.Dequeue());
        }
    }

    private sealed class CountingTool(string name, ToolRisk risk) : ITool
    {
        private int _invocations;
        public int InvocationCount => Volatile.Read(ref _invocations);

        public ToolDefinition Definition { get; } = new(
            name,
            "Test tool",
            new ToolInputSchema(
                new Dictionary<string, ToolValueType> { ["text"] = ToolValueType.String },
                new HashSet<string> { "text" }),
            risk);

        public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _invocations);
            return Task.FromResult(ToolResult.Success($"{name}:ok"));
        }
    }

    private sealed class BlockingTool(string name, ToolRisk risk, Func<CancellationToken, Task<ToolResult>> handler) : ITool
    {
        private int _invocations;
        public int InvocationCount => Volatile.Read(ref _invocations);

        public ToolDefinition Definition { get; } = new(
            name,
            "Blocking test tool",
            new ToolInputSchema(
                new Dictionary<string, ToolValueType> { ["text"] = ToolValueType.String },
                new HashSet<string> { "text" }),
            risk);

        public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _invocations);
            return handler(cancellationToken);
        }
    }

    private sealed class StaticApproval(bool approved) : IUserApproval
    {
        public Task<bool> RequestAsync(ToolDefinition tool, JsonElement arguments, string reason, CancellationToken cancellationToken) =>
            Task.FromResult(approved);
    }

    private sealed class RecordingTaskNotifier : ITaskNotifier
    {
        private readonly object _gate = new();
        private readonly List<TaskNotification> _notifications = [];
        private readonly List<(Func<TaskNotification, bool> Predicate, TaskCompletionSource<TaskNotification> Waiter)> _waiters = [];

        public IReadOnlyList<TaskNotification> Notifications
        {
            get
            {
                lock (_gate)
                    return _notifications.ToArray();
            }
        }

        public Task NotifyAsync(TaskNotification notification, CancellationToken cancellationToken)
        {
            List<TaskCompletionSource<TaskNotification>> matched = [];
            lock (_gate)
            {
                _notifications.Add(notification);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Predicate(notification))
                    {
                        matched.Add(_waiters[i].Waiter);
                        _waiters.RemoveAt(i);
                    }
                }
            }
            foreach (var waiter in matched)
                waiter.TrySetResult(notification);
            return Task.CompletedTask;
        }

        public Task<TaskNotification> WaitForNotificationAsync(Func<TaskNotification, bool> predicate, TimeSpan timeout)
        {
            TaskCompletionSource<TaskNotification> tcs;
            lock (_gate)
            {
                var existing = _notifications.FirstOrDefault(predicate);
                if (existing is not null)
                    return Task.FromResult(existing);
                tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((predicate, tcs));
            }
            return tcs.Task.WaitAsync(timeout);
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class FixedTaskNewsSearchProvider(string url) : INewsSearchProvider
    {
        public Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WebSearchResult>>([new("Axis release", url, "Release snippet", DateTimeOffset.UtcNow.AddHours(-1))]);

        public Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, TimeSpan window, bool generalNews, CancellationToken cancellationToken) =>
            SearchNewsAsync(query, resultCount, cancellationToken);
    }

    private sealed class StaticHtmlHandler(string html) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
    }

    private sealed class FaultInjectingTaskStore(ITaskStore inner, int failuresBeforeSuccess = 0) : ITaskStore
    {
        private int _remainingFailures = failuresBeforeSuccess;
        private int _remainingCreateTaskFailures;

        public int CreateTaskFailures
        {
            set => _remainingCreateTaskFailures = value;
        }

        public Action<long, BackgroundTaskStatus>? BeforeUpdateTaskState { get; set; }
        public Action<long, BackgroundTaskStatus>? AfterUpdateTaskState { get; set; }

        public IReadOnlyList<RecurringTaskRecord> GetDueRecurringTasks(DateTimeOffset nowUtc)
        {
            if (Interlocked.Decrement(ref _remainingFailures) >= 0)
                throw new IOException("Transient SQLite lock failure");
            return inner.GetDueRecurringTasks(nowUtc);
        }

        public BackgroundTaskRecord CreateTask(string title, string prompt, long? recurringTaskId = null, DateTimeOffset? nowUtc = null)
        {
            if (Interlocked.Decrement(ref _remainingCreateTaskFailures) >= 0)
                throw new IOException("Transient failure creating task");
            return inner.CreateTask(title, prompt, recurringTaskId, nowUtc);
        }
        public BackgroundTaskRecord? GetTask(long id) => inner.GetTask(id);
        public IReadOnlyList<BackgroundTaskRecord> ListTasks(int limit = 100) => inner.ListTasks(limit);
        public bool UpdateTaskState(long id, BackgroundTaskStatus status, string? progressMessage = null, string? result = null, string? errorMessage = null, string? checkpointJson = null, bool preserveCheckpoint = true, PendingTaskApproval? pendingApproval = null, bool clearPendingApproval = false, bool setStartedUtc = false, bool setCompletedUtc = false, DateTimeOffset? nowUtc = null, bool allowFromFailed = false, bool clearErrorMessage = false, bool clearCompletedUtc = false, bool? notificationPending = null, bool pausedByUser = false)
        {
            BeforeUpdateTaskState?.Invoke(id, status);
            var updated = inner.UpdateTaskState(id, status, progressMessage, result, errorMessage, checkpointJson, preserveCheckpoint, pendingApproval, clearPendingApproval, setStartedUtc, setCompletedUtc, nowUtc, allowFromFailed, clearErrorMessage, clearCompletedUtc, notificationPending, pausedByUser);
            AfterUpdateTaskState?.Invoke(id, status);
            return updated;
        }
        public bool UpdateTaskProgress(long id, string progressMessage, string? checkpointJson = null, DateTimeOffset? nowUtc = null) =>
            inner.UpdateTaskProgress(id, progressMessage, checkpointJson, nowUtc);
        public int RecoverInterruptedTasks(DateTimeOffset? nowUtc = null) => inner.RecoverInterruptedTasks(nowUtc);
        public bool HasBlockingTaskForSchedule(long recurringTaskId) => inner.HasBlockingTaskForSchedule(recurringTaskId);
        public IReadOnlyList<BackgroundTaskRecord> SupersedeInterruptedTasksForSchedule(long recurringTaskId, long newTaskId, DateTimeOffset? nowUtc = null) =>
            inner.SupersedeInterruptedTasksForSchedule(recurringTaskId, newTaskId, nowUtc);
        public IReadOnlyList<BackgroundTaskRecord> ConsumePendingNotifications(DateTimeOffset? nowUtc = null) => inner.ConsumePendingNotifications(nowUtc);
        public bool MarkNotificationDelivered(long id, DateTimeOffset? nowUtc = null) => inner.MarkNotificationDelivered(id, nowUtc);
        public bool DeleteTask(long id) => inner.DeleteTask(id);
        public RecurringTaskRecord CreateRecurringTask(string title, string prompt, RecurringScheduleKind scheduleKind, int? intervalSeconds, string? dailyTime, DateTimeOffset nextRunUtc, DateTimeOffset? nowUtc = null) =>
            inner.CreateRecurringTask(title, prompt, scheduleKind, intervalSeconds, dailyTime, nextRunUtc, nowUtc);
        public RecurringTaskRecord? GetRecurringTask(long id) => inner.GetRecurringTask(id);
        public IReadOnlyList<RecurringTaskRecord> ListRecurringTasks(int limit = 100) => inner.ListRecurringTasks(limit);
        public bool UpdateRecurringTaskSchedule(long id, DateTimeOffset nextRunUtc, DateTimeOffset? lastRunUtc, DateTimeOffset? nowUtc = null) =>
            inner.UpdateRecurringTaskSchedule(id, nextRunUtc, lastRunUtc, nowUtc);
        public bool SetRecurringTaskEnabled(long id, bool enabled, DateTimeOffset? nextRunUtc = null, DateTimeOffset? nowUtc = null) =>
            inner.SetRecurringTaskEnabled(id, enabled, nextRunUtc, nowUtc);
        public bool DeleteRecurringTask(long id) => inner.DeleteRecurringTask(id);
    }
}
