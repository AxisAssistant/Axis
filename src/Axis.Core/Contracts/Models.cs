using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Models;

public sealed record ConversationMessage(
    string Role,
    string Content,
    string? ToolName = null,
    string? ToolCallId = null,
    IReadOnlyList<ModelToolCall>? ToolCalls = null);

public sealed record ModelRequest(
    IReadOnlyList<ConversationMessage> Messages,
    IReadOnlyList<ToolDefinition> Tools,
    string? ReasoningEffort = null,
    int MaxOutputTokens = 4096);

public sealed record ModelToolCall(string Id, string Name, JsonElement Arguments);

public sealed record ModelTurn(string? Content, IReadOnlyList<ModelToolCall> ToolCalls)
{
    public static ModelTurn Reply(string content) => new(content, Array.Empty<ModelToolCall>());
}

public interface ILocalModel
{
    Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken);
}

public sealed record AssistantReply(string Content, IReadOnlyList<ConversationMessage> Transcript);

public sealed class ModelProtocolException(string message) : Exception(message);
