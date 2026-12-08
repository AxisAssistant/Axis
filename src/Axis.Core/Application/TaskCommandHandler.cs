using System.Globalization;
using System.Text;
using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>Handles CLI slash commands for background and recurring tasks.</summary>
public sealed class TaskCommandHandler(
    BackgroundTaskManager taskManager,
    RecurringTaskScheduler recurringScheduler,
    TimeZoneInfo? displayTimeZone = null)
{
    private readonly BackgroundTaskManager _taskManager = taskManager ?? throw new ArgumentNullException(nameof(taskManager));
    private readonly RecurringTaskScheduler _recurringScheduler = recurringScheduler ?? throw new ArgumentNullException(nameof(recurringScheduler));
    private readonly TimeZoneInfo _displayTimeZone = displayTimeZone ?? TimeZoneInfo.Local;

    public static bool CanHandle(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;
        var trimmed = input.Trim();
        return trimmed.Equals("/tasks", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("/task", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("/task ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("/bg", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("/bg ", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> HandleAsync(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Equals("/tasks", StringComparison.OrdinalIgnoreCase))
            return FormatTaskList();

        if (trimmed.Equals("/bg", StringComparison.OrdinalIgnoreCase))
            return "Usage: /bg <task prompt>";

        if (trimmed.StartsWith("/bg ", StringComparison.OrdinalIgnoreCase))
            return StartTask(trimmed[4..].Trim());

        if (trimmed.Equals("/task", StringComparison.OrdinalIgnoreCase))
            return HelpText;

        var remainder = trimmed[5..].Trim();
        if (long.TryParse(remainder, NumberStyles.None, CultureInfo.InvariantCulture, out var taskId))
            return FormatTaskDetails(taskId);

        var parts = remainder.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return HelpText;

        var subcommand = parts[0].ToLowerInvariant();
        var args = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        return subcommand switch
        {
            "run" => StartTask(args),
            "pause" => await HandleIdCommandAsync(args, "pause", _taskManager.PauseTaskAsync).ConfigureAwait(false),
            "resume" => HandleIdCommand(args, "resume", _taskManager.ResumeTask),
            "cancel" => await HandleIdCommandAsync(args, "cancel", _taskManager.CancelTaskAsync).ConfigureAwait(false),
            "delete" => HandleIdCommand(args, "delete", _taskManager.DeleteTask),
            "approve" => HandleIdCommand(args, "approve", id => _taskManager.RespondToApproval(id, approved: true)),
            "deny" => HandleIdCommand(args, "deny", id => _taskManager.RespondToApproval(id, approved: false)),
            "schedules" => FormatScheduleList(),
            "schedule" => HandleScheduleCommand(args),
            "help" => HelpText,
            _ => $"Unknown /task subcommand '{parts[0]}'.\n{HelpText}"
        };
    }

    private string StartTask(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return "Usage: /task run <task prompt>";

        try
        {
            var created = _taskManager.StartTask(prompt);
            return $"Started background task #{created.Id}: {created.Title}\nUse /task {created.Id} to inspect progress or /tasks to list all tasks.";
        }
        catch (ArgumentException exception)
        {
            return exception.Message;
        }
    }

    private static string HandleIdCommand(string args, string commandName, Func<long, TaskActionResult> action)
    {
        if (!long.TryParse(args, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return $"Usage: /task {commandName} <id>";
        return action(id).Message;
    }

    private static async Task<string> HandleIdCommandAsync(string args, string commandName, Func<long, Task<TaskActionResult>> action)
    {
        if (!long.TryParse(args, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return $"Usage: /task {commandName} <id>";
        var result = await action(id).ConfigureAwait(false);
        return result.Message;
    }

    private string HandleScheduleCommand(string args)
    {
        if (string.IsNullOrWhiteSpace(args))
            return ScheduleUsageText;

        var parts = args.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return ScheduleUsageText;

        var action = parts[0].ToLowerInvariant();
        if (action is "pause" or "resume" or "remove" or "delete")
        {
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var scheduleId))
                return $"Usage: /task schedule {action} <schedule-id>";

            return action switch
            {
                "pause" => _recurringScheduler.PauseSchedule(scheduleId)
                    ? $"Paused recurring schedule #{scheduleId}."
                    : $"Recurring schedule #{scheduleId} was not found.",
                "resume" => _recurringScheduler.ResumeSchedule(scheduleId)
                    ? $"Resumed recurring schedule #{scheduleId}."
                    : $"Recurring schedule #{scheduleId} was not found.",
                _ => _recurringScheduler.DeleteSchedule(scheduleId)
                    ? $"Removed recurring schedule #{scheduleId}."
                    : $"Recurring schedule #{scheduleId} was not found."
            };
        }

        if (parts.Length < 3)
            return ScheduleUsageText;

        if (!RecurringScheduleCalculator.TryParseSpec(parts[0], parts[1], out var kind, out var intervalSeconds, out var dailyTime, out var error))
            return error!;

        try
        {
            var schedule = _recurringScheduler.CreateSchedule(parts[2], kind, intervalSeconds, dailyTime);
            var nextLocal = FormatLocalTime(schedule.NextRunUtc);
            return $"Created recurring schedule #{schedule.Id} ({RecurringScheduleCalculator.FormatSchedule(schedule)}): {schedule.Title}\n" +
                   $"Next run: {nextLocal} (runs while Axis is open; missed runs fire once on startup).";
        }
        catch (ArgumentException exception)
        {
            return exception.Message;
        }
    }

    private string FormatTaskList()
    {
        var tasks = _taskManager.ListTasks();
        var schedules = _recurringScheduler.ListSchedules();
        var sb = new StringBuilder();
        if (tasks.Count == 0)
        {
            sb.AppendLine("No background tasks yet. Start one with /task run <prompt>.");
        }
        else
        {
            foreach (var task in tasks)
            {
                // Titles and progress text can carry model-chosen text (for example a tool name), so each task stays on one line.
                var recurringTag = task.RecurringTaskId.HasValue ? $" (schedule #{task.RecurringTaskId})" : string.Empty;
                var progressText = TaskNotificationFormatter.SanitizeSingleLine(task.ProgressMessage);
                var progress = progressText.Length == 0 ? string.Empty : $" — {progressText}";
                sb.AppendLine($"#{task.Id} [{task.Status}]{recurringTag} {SafeTitle(task)}{progress}");
            }
        }

        if (schedules.Count > 0)
            sb.AppendLine($"Recurring schedules: {schedules.Count} (use /task schedules to list).");

        return sb.ToString().TrimEnd();
    }

    private string FormatTaskDetails(long id)
    {
        var task = _taskManager.GetTask(id);
        if (task is null)
            return $"Task #{id} was not found.";

        // The prompt, progress, result and error can all hold text Axis did not write. They are shown one line at
        // a time or as quoted blocks, so they cannot imitate Axis output or send escape sequences to the terminal.
        var sb = new StringBuilder();
        sb.AppendLine($"Task #{task.Id}: {SafeTitle(task)}");
        sb.AppendLine($"Status: {task.Status}");
        if (task.RecurringTaskId.HasValue)
            sb.AppendLine($"Schedule: #{task.RecurringTaskId}");
        sb.AppendLine("Prompt:");
        sb.AppendLine(TaskNotificationFormatter.FormatUntrustedBodyBlock(task.Prompt));
        var progress = TaskNotificationFormatter.SanitizeSingleLine(task.ProgressMessage);
        if (progress.Length > 0)
            sb.AppendLine($"Progress: {progress}");
        sb.AppendLine($"Created: {FormatLocalTime(task.CreatedUtc)}");
        sb.AppendLine($"Updated: {FormatLocalTime(task.UpdatedUtc)}");
        if (task.StartedUtc.HasValue)
            sb.AppendLine($"Started: {FormatLocalTime(task.StartedUtc.Value)}");
        if (task.CompletedUtc.HasValue)
            sb.AppendLine($"Finished: {FormatLocalTime(task.CompletedUtc.Value)}");

        if (task.PendingApproval is { } approval)
        {
            sb.AppendLine("Pending approval:");
            sb.AppendLine($"  Tool: {TaskNotificationFormatter.SanitizeSingleLine(approval.ToolName, "unknown_tool")}");
            sb.AppendLine($"  Reason: {TaskNotificationFormatter.SanitizeSingleLine(approval.Reason, "User confirmation required.")}");
            sb.AppendLine($"  Arguments: {TaskNotificationFormatter.EscapeExactForDisplay(approval.ArgumentsJson, "{}")}");
            sb.AppendLine($"  Respond with /task approve {task.Id}, /task deny {task.Id}, or /task cancel {task.Id}.");
        }

        if (!string.IsNullOrWhiteSpace(task.Result))
        {
            sb.AppendLine("Result:");
            sb.AppendLine(TaskNotificationFormatter.FormatUntrustedBodyBlock(task.Result));
        }

        if (!string.IsNullOrWhiteSpace(task.ErrorMessage))
        {
            sb.AppendLine("Error:");
            sb.AppendLine(TaskNotificationFormatter.FormatUntrustedBodyBlock(task.ErrorMessage));
        }

        return sb.ToString().TrimEnd();
    }

    private static string SafeTitle(BackgroundTaskRecord task) =>
        TaskNotificationFormatter.SanitizeSingleLine(task.Title, $"Task #{task.Id}");

    private string FormatScheduleList()
    {
        var schedules = _recurringScheduler.ListSchedules();
        if (schedules.Count == 0)
            return "No recurring schedules. Add one with /task schedule every 30m <prompt> or /task schedule daily 09:00 <prompt>.";

        var sb = new StringBuilder();
        foreach (var schedule in schedules)
        {
            var state = schedule.Enabled ? "Enabled" : "Paused";
            var nextLocal = FormatLocalTime(schedule.NextRunUtc);
            var title = TaskNotificationFormatter.SanitizeSingleLine(schedule.Title, $"Schedule #{schedule.Id}");
            sb.AppendLine($"#{schedule.Id} [{state}] {RecurringScheduleCalculator.FormatSchedule(schedule)} — {title} (next: {nextLocal})");
        }
        return sb.ToString().TrimEnd();
    }

    private string FormatLocalTime(DateTimeOffset utc) =>
        TimeZoneInfo.ConvertTime(utc, _displayTimeZone).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private const string ScheduleUsageText =
        "Usage:\n" +
        "  /task schedule every <30s|15m|2h|1d> <prompt>\n" +
        "  /task schedule daily <HH:mm> <prompt>\n" +
        "  /task schedule pause <schedule-id>\n" +
        "  /task schedule resume <schedule-id>\n" +
        "  /task schedule remove <schedule-id>";

    private const string HelpText =
        "Background task commands:\n" +
        "  /tasks                     List background tasks and statuses\n" +
        "  /task <id>                 Show task progress, pending approval, and result\n" +
        "  /task run <prompt>         Start a background task (alias: /bg <prompt>)\n" +
        "  /task pause <id>           Pause a running task\n" +
        "  /task resume <id>          Resume a paused or failed task from its checkpoint\n" +
        "  /task cancel <id>          Cancel a task\n" +
        "  /task delete <id>          Delete a completed, failed, or cancelled task record\n" +
        "  /task approve <id>         Approve a task's pending action\n" +
        "  /task deny <id>            Deny a task's pending action\n" +
        "  /task schedules            List recurring task schedules\n" +
        "  /task schedule ...         Create, pause, resume, or remove recurring schedules";
}
