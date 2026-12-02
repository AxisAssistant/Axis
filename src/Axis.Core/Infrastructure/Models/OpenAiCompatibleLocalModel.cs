using System.Net.Http.Json;
using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Models;
using Axis.Core.Infrastructure.Plugins;

namespace Axis.Core.Infrastructure.Models;

/// <summary>
/// Adapter for a local inference server exposing the OpenAI Chat Completions wire format.
/// It is endpoint-configurable and does not select or start a model runtime.
/// </summary>
/// <param name="onWarning">Receives one-time notices, such as the server rejecting the optional reasoning hint.</param>
public sealed class OpenAiCompatibleLocalModel(
    HttpClient httpClient,
    Uri completionEndpoint,
    string modelName,
    Action<string>? onWarning = null) : ILocalModel
{
    private volatile bool _reasoningEffortUnsupported;

    public async Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        using var response = await SendCompletionAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (errorBody.Length > 600)
                errorBody = errorBody[..600] + "…";
            throw new ModelProtocolException($"Local model endpoint returned HTTP {(int)response.StatusCode}: {errorBody}");
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
            !choices[0].TryGetProperty("message", out var message))
            throw new ModelProtocolException("Local model response did not contain a chat completion message.");

        var hasToolResults = HasToolResultsInCurrentTurn(request.Messages);
        var isLengthLimited = choices[0].TryGetProperty("finish_reason", out var finishReason) &&
            finishReason.ValueKind == JsonValueKind.String && finishReason.GetString() == "length";
        if (isLengthLimited)
        {
            // A summary of tool results that hit the limit is returned as partial text so callers can still use
            // the tool output and show what was written. Truncated tool calls or standalone replies stay errors.
            if (hasToolResults && (!message.TryGetProperty("tool_calls", out var incompleteCalls) ||
                                   incompleteCalls.ValueKind != JsonValueKind.Array || incompleteCalls.GetArrayLength() == 0))
            {
                var partial = message.TryGetProperty("content", out var partialElement) &&
                    partialElement.ValueKind == JsonValueKind.String
                    ? partialElement.GetString() ?? string.Empty
                    : string.Empty;
                return new(partial, Array.Empty<ModelToolCall>(), IsTruncated: true);
            }
            throw new ModelProtocolException($"Local model stopped at a token limit (response limit or model context window). Increase AXIS_MODEL_MAX_OUTPUT_TOKENS if the response cap is low, or reduce the conversation context.");
        }

        string? content = null;
        if (message.TryGetProperty("content", out var contentElement) && contentElement.ValueKind == JsonValueKind.String)
            content = contentElement.GetString();

        var calls = new List<ModelToolCall>();
        if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in toolCalls.EnumerateArray())
            {
                var id = RequiredString(item, "id");
                if (!item.TryGetProperty("function", out var function))
                    throw new ModelProtocolException("Tool call omitted its function object.");
                var name = RequiredString(function, "name");
                var argumentsText = RequiredString(function, "arguments");
                try
                {
                    using var arguments = JsonDocument.Parse(argumentsText);
                    calls.Add(new(id, name, arguments.RootElement.Clone()));
                }
                catch (JsonException exception)
                {
                    throw new ModelProtocolException($"Tool '{name}' returned malformed JSON arguments: {exception.Message}");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(content) && calls.Count == 0)
        {
            if (hasToolResults)
                return ModelTurn.Reply(string.Empty);
            throw new ModelProtocolException("Local model returned neither text nor tool calls.");
        }
        return new(content, calls);
    }

    private async Task<HttpResponseMessage> SendCompletionAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = modelName,
            ["messages"] = request.Messages.Select(ToWireMessage).ToArray(),
            ["tools"] = request.Tools.Select(ToWireTool).ToArray(),
            ["max_tokens"] = request.MaxOutputTokens
        };
        var sendsReasoningEffort = !string.IsNullOrWhiteSpace(request.ReasoningEffort) && !_reasoningEffortUnsupported;
        if (sendsReasoningEffort)
            payload["reasoning_effort"] = request.ReasoningEffort;

        var response = await httpClient.PostAsJsonAsync(completionEndpoint, payload, cancellationToken).ConfigureAwait(false);
        if (!sendsReasoningEffort ||
            response.StatusCode is not (System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity))
            return response;

        // ReadAsStringAsync buffers the content, so the caller can still read the error body if we do not retry.
        var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!RejectsReasoningEffort(errorBody))
            return response;

        response.Dispose();
        _reasoningEffortUnsupported = true;
        onWarning?.Invoke(
            $"The local model server rejected reasoning_effort={request.ReasoningEffort}. " +
            "Axis will stop sending it for this session, so the model's own reasoning default applies.");
        payload.Remove("reasoning_effort");
        return await httpClient.PostAsJsonAsync(completionEndpoint, payload, cancellationToken).ConfigureAwait(false);
    }

    // Specific phrases only: the error body can echo the model name, which may itself contain words like "thinking".
    private static readonly string[] ReasoningRejectionPhrases =
    [
        "reasoning_effort", "reasoning effort", "reasoning-effort", "support thinking", "thinking is not supported"
    ];

    private static bool RejectsReasoningEffort(string errorBody) =>
        ReasoningRejectionPhrases.Any(phrase => errorBody.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    /// <summary>Only tool results after the latest user message belong to the turn being generated.</summary>
    private static bool HasToolResultsInCurrentTurn(IReadOnlyList<ConversationMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index].Role == "tool")
                return true;
            if (messages[index].Role == "user")
                return false;
        }
        return false;
    }

    private static object ToWireMessage(ConversationMessage message)
    {
        if (message.Role == "tool")
            return new { role = "tool", tool_call_id = message.ToolCallId, name = message.ToolName, content = message.Content };

        if (message.Role == "assistant" && message.ToolCalls is { Count: > 0 })
        {
            var toolCalls = message.ToolCalls.Select(call => new
            {
                id = call.Id,
                type = "function",
                function = new { name = call.Name, arguments = call.Arguments.GetRawText() }
            }).ToArray();
            return new { role = message.Role, content = message.Content.Length == 0 ? null : message.Content, tool_calls = toolCalls };
        }

        return new { role = message.Role, content = message.Content };
    }

    private static object ToWireTool(ToolDefinition tool)
    {
        if (PluginTool.TryGetRawSchema(tool, out var rawSchema) && rawSchema is not null)
        {
            var pluginParameters = PluginSchemaCache.GetValue(tool, _ =>
            {
                using var parsed = JsonDocument.Parse(rawSchema);
                return new CachedPluginSchema(parsed.RootElement.Clone());
            }).Value;
            return new
            {
                type = "function",
                function = new { name = tool.Name, description = tool.Description, parameters = pluginParameters }
            };
        }
        var properties = tool.InputSchema.Properties.ToDictionary(
            pair => pair.Key,
            pair => (object)new { type = ToJsonType(pair.Value) });
        var parameters = new
        {
            type = "object",
            properties,
            required = tool.InputSchema.Required,
            additionalProperties = tool.InputSchema.AllowAdditionalProperties
        };
        return new
        {
            type = "function",
            function = new { name = tool.Name, description = tool.Description, parameters }
        };
    }

    private sealed record CachedPluginSchema(JsonElement Value);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolDefinition, CachedPluginSchema> PluginSchemaCache = new();

    private static string ToJsonType(ToolValueType type) => type switch
    {
        ToolValueType.String => "string",
        ToolValueType.Integer => "integer",
        ToolValueType.Number => "number",
        ToolValueType.Boolean => "boolean",
        ToolValueType.Object => "object",
        ToolValueType.Array => "array",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static string RequiredString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new ModelProtocolException($"Local model response omitted '{property}'.");
        return value.GetString()!;
    }
}
