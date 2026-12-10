using System.Text.Json;
using Axis.Core.Contracts;
using Json.Schema;

namespace Axis.Core.Application;

/// <summary>Single execution boundary: resolve, validate and authorize every tool call before invocation.</summary>
public sealed class ExecutionGateway(
    IToolRegistry registry,
    IPermissionPolicy policy,
    IUserApproval approval) : IExecutionGateway
{
    static ExecutionGateway() => AppContext.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromSeconds(1));

    public async Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!registry.TryGet(call.Name, out var tool) || tool is null)
            return ToolResult.Failure("tool_not_found", $"No tool named '{call.Name}' is registered.");

        var validationError = Validate(tool.Definition.InputSchema, call.Arguments);
        if (validationError is not null)
            return ToolResult.Failure("invalid_arguments", validationError);

        var decision = policy.Evaluate(tool.Definition, call.Arguments);
        if (decision.Outcome == PolicyOutcome.Deny)
            return ToolResult.Failure("policy_denied", decision.Reason);
        if (decision.Outcome == PolicyOutcome.RequireConfirmation &&
            !await approval.RequestAsync(tool.Definition, call.Arguments, decision.Reason, cancellationToken).ConfigureAwait(false))
            return ToolResult.Failure("approval_denied", "The user did not approve this action.");

        cancellationToken.ThrowIfCancellationRequested();
        return await tool.InvokeAsync(call.Arguments, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ToolResult> ExecuteAsync(ITool expectedTool, ToolCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedTool);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(expectedTool.Definition.Name, call.Name, StringComparison.OrdinalIgnoreCase) ||
            !registry.TryGet(call.Name, out var registered) || !ReferenceEquals(registered, expectedTool))
            return ToolResult.Failure("tool_not_found", $"The expected tool '{call.Name}' is no longer registered.");

        var validationError = Validate(expectedTool.Definition.InputSchema, call.Arguments);
        if (validationError is not null)
            return ToolResult.Failure("invalid_arguments", validationError);
        var decision = policy.Evaluate(expectedTool.Definition, call.Arguments);
        if (decision.Outcome == PolicyOutcome.Deny)
            return ToolResult.Failure("policy_denied", decision.Reason);
        if (decision.Outcome == PolicyOutcome.RequireConfirmation &&
            !await approval.RequestAsync(expectedTool.Definition, call.Arguments, decision.Reason, cancellationToken).ConfigureAwait(false))
            return ToolResult.Failure("approval_denied", "The user did not approve this action.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!registry.TryGet(call.Name, out registered) || !ReferenceEquals(registered, expectedTool))
            return ToolResult.Failure("tool_not_found", $"The expected tool '{call.Name}' is no longer registered.");
        return await expectedTool.InvokeAsync(call.Arguments, cancellationToken).ConfigureAwait(false);
    }

    private static string? Validate(ToolInputSchema schema, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return "Tool arguments must be a JSON object.";

        if (schema.JsonSchema is { } jsonSchema)
            return ValidateJsonSchema(jsonSchema, arguments);

        foreach (var required in schema.Required)
            if (!arguments.TryGetProperty(required, out _))
                return $"Required argument '{required}' is missing.";

        foreach (var property in arguments.EnumerateObject())
        {
            if (!schema.Properties.TryGetValue(property.Name, out var expected))
            {
                if (!schema.AllowAdditionalProperties)
                    return $"Argument '{property.Name}' is not declared by the tool.";
                continue;
            }

            if (!Matches(property.Value, expected))
                return $"Argument '{property.Name}' must have type {expected}.";
        }

        return null;
    }

    private static string? ValidateJsonSchema(JsonElement schemaElement, JsonElement arguments)
    {
        const int maxSchemaBytes = 64 * 1024;
        if (schemaElement.ValueKind != JsonValueKind.Object ||
            System.Text.Encoding.UTF8.GetByteCount(schemaElement.GetRawText()) > maxSchemaBytes)
            return "The tool provided an invalid or oversized JSON Schema.";

        // Schemas originate from an untrusted plugin. Allow in-document references only; schema
        // validation must never fetch a URL or read another file on the plugin's behalf.
        if (ContainsExternalReference(schemaElement))
            return "The tool JSON Schema contains an external reference, which is not allowed.";

        try
        {
            var buildOptions = new BuildOptions
            {
                Dialect = Dialect.Draft202012,
                SchemaRegistry = new SchemaRegistry()
            };
            var parsed = JsonSchema.FromText(schemaElement.GetRawText(), buildOptions);
            return parsed.Evaluate(arguments).IsValid
                ? null
                : "Tool arguments do not match the tool's JSON Schema.";
        }
        catch (Exception)
        {
            return "The tool provided an invalid JSON Schema.";
        }
    }

    private static bool ContainsExternalReference(JsonElement element)
    {
        var pending = new Stack<(JsonElement Element, int Depth)>();
        pending.Push((element, 0));
        var visited = 0;
        while (pending.Count > 0)
        {
            var (current, depth) = pending.Pop();
            if (++visited > 10_000 || depth > 64)
                return true;
            if (current.ValueKind == JsonValueKind.Object)
            {
                var schemaChildren = new List<JsonElement>();
                foreach (var property in current.EnumerateObject())
                {
                    if ((property.Name is "$ref" or "$dynamicRef") &&
                        (property.Value.ValueKind != JsonValueKind.String ||
                         property.Value.GetString() is not { } reference || !reference.StartsWith('#')))
                        return true;
                    switch (property.Name)
                    {
                        case "$defs":
                        case "definitions":
                        case "properties":
                        case "patternProperties":
                        case "dependentSchemas":
                            if (property.Value.ValueKind == JsonValueKind.Object)
                                schemaChildren.AddRange(property.Value.EnumerateObject().Select(child => child.Value));
                            break;
                        case "items":
                        case "additionalProperties":
                        case "unevaluatedProperties":
                        case "propertyNames":
                        case "contains":
                        case "not":
                        case "if":
                        case "then":
                        case "else":
                        case "contentSchema":
                            if (property.Value.ValueKind == JsonValueKind.Object)
                                schemaChildren.Add(property.Value);
                            break;
                        case "allOf":
                        case "anyOf":
                        case "oneOf":
                            if (property.Value.ValueKind == JsonValueKind.Array)
                                schemaChildren.AddRange(property.Value.EnumerateArray());
                            break;
                    }
                }
                foreach (var child in schemaChildren)
                    pending.Push((child, depth + 1));
            }
        }
        return false;
    }

    private static bool Matches(JsonElement value, ToolValueType expected) => expected switch
    {
        ToolValueType.String => value.ValueKind == JsonValueKind.String,
        ToolValueType.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        ToolValueType.Number => value.ValueKind == JsonValueKind.Number,
        ToolValueType.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        ToolValueType.Object => value.ValueKind == JsonValueKind.Object,
        ToolValueType.Array => value.ValueKind == JsonValueKind.Array,
        _ => false
    };
}
