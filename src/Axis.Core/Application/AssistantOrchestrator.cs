using Axis.Core.Contracts;
using Axis.Core.Models;
using System.Text.Json;

namespace Axis.Core.Application;

/// <summary>Coordinates local model turns and tool execution without implementing provider-specific behavior.</summary>
public sealed class AssistantOrchestrator(
    ILocalModel model,
    IReadOnlyList<ITool> tools,
    IExecutionGateway execution,
    int maxToolRounds = 4,
    int maxToolCallsPerTurn = 8,
    Action<ToolCall>? onToolCall = null,
    string? modelReasoningEffort = null,
    int maxModelOutputTokens = 4096)
{
    public async Task<AssistantReply> RespondAsync(
        IReadOnlyList<ConversationMessage> priorMessages,
        string userText,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userText))
            throw new ArgumentException("User text cannot be empty.", nameof(userText));
        if (maxToolRounds < 1)
            throw new ArgumentOutOfRangeException(nameof(maxToolRounds));
        if (maxToolCallsPerTurn < 1)
            throw new ArgumentOutOfRangeException(nameof(maxToolCallsPerTurn));

        var transcript = new List<ConversationMessage>(priorMessages) { new("user", userText) };
        var toolCallCount = 0;
        for (var round = 0; round < maxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var turn = await model.GenerateAsync(new(
                transcript, tools.Select(t => t.Definition).ToArray(), modelReasoningEffort, maxModelOutputTokens), cancellationToken)
                .ConfigureAwait(false);

            if (turn.ToolCalls.Count == 0)
            {
                if (turn.Content is null)
                    throw new ModelProtocolException("The model returned neither a reply nor tool calls.");
                transcript.Add(new("assistant", turn.Content));
                return new(turn.Content, transcript, turn.IsTruncated);
            }

            if (toolCallCount + turn.ToolCalls.Count > maxToolCallsPerTurn)
                throw new ModelProtocolException($"The model exceeded the configured limit of {maxToolCallsPerTurn} tool calls for this turn.");

            var toolCalls = turn.ToolCalls.ToArray();
            transcript.Add(new("assistant", turn.Content ?? string.Empty, ToolCalls: toolCalls));
            for (var callIndex = 0; callIndex < toolCalls.Length; callIndex++)
            {
                var call = toolCalls[callIndex];
                toolCallCount++;
                cancellationToken.ThrowIfCancellationRequested();
                onToolCall?.Invoke(new(call.Name, call.Arguments));
                var result = await execution.ExecuteAsync(new(call.Name, call.Arguments), cancellationToken).ConfigureAwait(false);
                var toolResult = JsonSerializer.Serialize(new
                {
                    succeeded = result.Succeeded,
                    content = result.Content,
                    errorCode = result.ErrorCode
                });
                transcript.Add(new("tool", toolResult, call.Name, call.Id));
                if (!result.Succeeded && result.StopTurnOnFailure)
                {
                    for (var skippedIndex = callIndex + 1; skippedIndex < toolCalls.Length; skippedIndex++)
                    {
                        var skippedCall = toolCalls[skippedIndex];
                        var skippedResult = JsonSerializer.Serialize(new
                        {
                            succeeded = false,
                            content = "Not run because an earlier tool failure stopped this turn.",
                            errorCode = "turn_stopped"
                        });
                        transcript.Add(new("tool", skippedResult, skippedCall.Name, skippedCall.Id));
                    }
                    var failureMessage = $"{call.Name} failed: {result.Content}";
                    transcript.Add(new("assistant", failureMessage));
                    return new(failureMessage, transcript, StoppedByToolFailure: true);
                }
            }
        }

        throw new ModelProtocolException($"The model exceeded the configured limit of {maxToolRounds} tool rounds.");
    }
}
