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

/// <param name="IsTruncated">
/// True when the model stopped at a token limit while summarizing tool results; <see cref="Content"/> then holds
/// whatever partial text was produced (possibly empty).
/// </param>
public sealed record ModelTurn(string? Content, IReadOnlyList<ModelToolCall> ToolCalls, bool IsTruncated = false)
{
    public static ModelTurn Reply(string content) => new(content, Array.Empty<ModelToolCall>());
}

public interface ILocalModel
{
    Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken);
}

public sealed record AssistantReply(
    string Content,
    IReadOnlyList<ConversationMessage> Transcript,
    bool IsTruncated = false,
    bool StoppedByToolFailure = false);

public sealed class ModelProtocolException(string message) : Exception(message);
