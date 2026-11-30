using System.Net.Http.Json;
using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Models;

namespace Axis.Core.Infrastructure.Models;

/// <summary>
/// Adapter for a local inference server exposing the OpenAI Chat Completions wire format.
/// It is endpoint-configurable and does not select or start a model runtime.
/// </summary>
public sealed class OpenAiCompatibleLocalModel(HttpClient httpClient, Uri completionEndpoint, string modelName) : ILocalModel
{
    public async Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        var payload = new
        {
            model = modelName,
            messages = request.Messages.Select(ToWireMessage).ToArray(),
            tools = request.Tools.Select(ToWireTool).ToArray(),
            reasoning_effort = request.DisableThinking ? "none" : "high",
            max_tokens = request.MaxOutputTokens
        };

        using var response = await httpClient.PostAsJsonAsync(completionEndpoint, payload, cancellationToken).ConfigureAwait(false);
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

        if (choices[0].TryGetProperty("finish_reason", out var finishReason) &&
            finishReason.ValueKind == JsonValueKind.String && finishReason.GetString() == "length")
            throw new ModelProtocolException($"Local model response reached its {request.MaxOutputTokens}-token output limit before completing. Increase AXIS_MODEL_MAX_OUTPUT_TOKENS or shorten the request.");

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
            throw new ModelProtocolException("Local model returned neither text nor tool calls.");
        return new(content, calls);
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
