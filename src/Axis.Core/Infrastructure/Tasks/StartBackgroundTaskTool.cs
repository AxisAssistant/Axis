using System.Text.Json;
using Axis.Core.Application;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Tasks;

/// <summary>
/// Interactive-session tool that schedules a persistent background task through <see cref="ExecutionGateway"/>.
/// Classified as <see cref="ToolRisk.SignificantSystemChange"/> so model-authored prompts always require explicit
/// user confirmation before starting a durable autonomous task, preventing untrusted content from launching tasks.
/// Not registered on background task workers so tasks cannot recursively spawn unbounded child tasks.
/// </summary>
public sealed class StartBackgroundTaskTool(BackgroundTaskManager taskManager) : ITool
{
    private readonly BackgroundTaskManager _taskManager = taskManager ?? throw new ArgumentNullException(nameof(taskManager));

    public ToolDefinition Definition { get; } = new(
        "start_background_task",
        "Request user confirmation to start a durable background task so the user can continue chatting while it runs. All tool calls inside the background task still pass through ExecutionGateway.",
        new ToolInputSchema(
            new Dictionary<string, ToolValueType>
            {
                ["prompt"] = ToolValueType.String,
                ["title"] = ToolValueType.String
            },
            new HashSet<string> { "prompt" }),
        ToolRisk.SignificantSystemChange);

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prompt = arguments.GetProperty("prompt").GetString();
        if (string.IsNullOrWhiteSpace(prompt))
            return Task.FromResult(ToolResult.Failure("invalid_arguments", "Prompt cannot be empty."));

        string? title = null;
        if (arguments.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String)
            title = titleElement.GetString();

        try
        {
            var record = _taskManager.StartTask(prompt, title);
            var payload = JsonSerializer.Serialize(new
            {
                taskId = record.Id,
                title = record.Title,
                status = record.Status.ToString()
            });
            return Task.FromResult(ToolResult.Success(payload));
        }
        catch (ArgumentException exception)
        {
            return Task.FromResult(ToolResult.Failure("invalid_arguments", exception.Message));
        }
        catch (ObjectDisposedException)
        {
            return Task.FromResult(ToolResult.Failure("task_manager_stopped", "Background task manager is shutting down."));
        }
    }
}
