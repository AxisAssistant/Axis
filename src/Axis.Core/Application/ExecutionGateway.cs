using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>Single execution boundary: resolve, validate and authorize every tool call before invocation.</summary>
public sealed class ExecutionGateway(
    IToolRegistry registry,
    IPermissionPolicy policy,
    IUserApproval approval) : IExecutionGateway
{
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

    private static string? Validate(ToolInputSchema schema, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return "Tool arguments must be a JSON object.";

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
