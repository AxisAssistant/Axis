using System.Text.Json;

namespace Axis.Core.Contracts;

public enum ToolValueType
{
    String,
    Integer,
    Number,
    Boolean,
    Object,
    Array
}

public enum ToolRisk
{
    ReadOnly,
    RoutineCommand,
    ReversibleWrite,
    PermanentDeletion,
    FinancialTransaction,
    SensitiveCommunication,
    SignificantSystemChange,
    PermissionSystemChange,
    ExternalSensitiveDisclosure,
    SelfPermissionEscalation,
    Unknown
}

public enum PolicyOutcome
{
    Allow,
    RequireConfirmation,
    Deny
}

public sealed record ToolInputSchema(
    IReadOnlyDictionary<string, ToolValueType> Properties,
    IReadOnlySet<string> Required,
    bool AllowAdditionalProperties = false,
    JsonElement? JsonSchema = null);

public sealed record ToolDefinition(
    string Name,
    string Description,
    ToolInputSchema InputSchema,
    ToolRisk Risk,
    IReadOnlySet<string>? ExternalDataArguments = null);

public sealed record ToolCall(string Name, JsonElement Arguments);

public sealed record ToolResult(bool Succeeded, string Content, string? ErrorCode = null, bool StopTurnOnFailure = false)
{
    public static ToolResult Success(string content) => new(true, content);
    public static ToolResult Failure(string code, string message, bool stopTurn = false) => new(false, message, code, stopTurn);
}

public sealed record PolicyDecision(PolicyOutcome Outcome, string Reason);

public interface ITool
{
    ToolDefinition Definition { get; }
    Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken);
}

public interface IToolRegistry
{
    bool TryGet(string name, out ITool? tool);
}

public interface IPermissionPolicy
{
    PolicyDecision Evaluate(ToolDefinition tool, JsonElement arguments);
}

public interface IUserApproval
{
    Task<bool> RequestAsync(ToolDefinition tool, JsonElement arguments, string reason, CancellationToken cancellationToken);
}

public interface IExecutionGateway
{
    Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken cancellationToken);

    /// <summary>Execute a specific registered tool instance without resolving a replaceable name again.</summary>
    Task<ToolResult> ExecuteAsync(ITool expectedTool, ToolCall call, CancellationToken cancellationToken);
}
