using System.Text.Json;
using System.Text.RegularExpressions;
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
        if (!SchemaEvaluationWithinBudget(schemaElement, arguments))
            return "The tool JSON Schema exceeds the validation work limit.";

        try
        {
            var buildOptions = new BuildOptions
            {
                Dialect = Dialect.Draft202012,
                SchemaRegistry = new SchemaRegistry()
            };
            if (!PatternsAreBounded(schemaElement))
                return "The tool JSON Schema contains a pattern that cannot be safely evaluated.";
            var parsed = JsonSchema.FromText(schemaElement.GetRawText(), buildOptions);
            return parsed.Evaluate(arguments, new EvaluationOptions { OutputFormat = OutputFormat.Flag }).IsValid
                ? null
                : "Tool arguments do not match the tool's JSON Schema.";
        }
        catch (Exception)
        {
            return "The tool provided an invalid JSON Schema.";
        }
    }

    private static bool SchemaEvaluationWithinBudget(JsonElement root, JsonElement arguments)
    {
        const int workLimit = 10_000;
        if (System.Text.Encoding.UTF8.GetByteCount(arguments.GetRawText()) > 1024 * 1024) return false;
        var inputNodes = CountJsonNodes(arguments, workLimit);
        if (inputNodes > workLimit) return false;
        var activeReferences = new HashSet<string>(StringComparer.Ordinal);
        return Estimate(root, "#", 0) is { } work && work <= workLimit - inputNodes;

        int? Estimate(JsonElement schema, string identity, int depth)
        {
            if (depth > 32 || !activeReferences.Add(identity)) return null;
            try
            {
                var work = 1;
                if (schema.ValueKind != JsonValueKind.Object) return work;
                foreach (var property in schema.EnumerateObject())
                {
                    if (property.Name is "$ref" or "$dynamicRef")
                    {
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            !TryResolveLocalReference(root, property.Value.GetString()!, out var referenced)) return null;
                        var referenceIdentity = property.Value.GetString()!;
                        var referenceWork = Estimate(referenced, referenceIdentity, depth + 1);
                        if (referenceWork is null || work > workLimit - referenceWork.Value) return null;
                        work += referenceWork.Value;
                        continue;
                    }

                    var children = SchemaChildren(property).ToArray();
                    foreach (var child in children)
                    {
                        if (work >= workLimit) return null;
                        var childWork = Estimate(child.Element, $"{identity}/{property.Name}/{child.Index}", depth + 1);
                        if (childWork is null || work > workLimit - childWork.Value) return null;
                        work += childWork.Value;
                    }
                    if (work > workLimit) return null;
                }
                return work;
            }
            finally { activeReferences.Remove(identity); }
        }
    }

    private static IEnumerable<(JsonElement Element, int Index)> SchemaChildren(JsonProperty property)
    {
        if (property.Name is "$defs" or "definitions" or "properties" or "patternProperties" or "dependentSchemas")
        {
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                var index = 0;
                foreach (var child in property.Value.EnumerateObject()) yield return (child.Value, index++);
            }
            yield break;
        }
        if (property.Name is "allOf" or "anyOf" or "oneOf" or "prefixItems")
        {
            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var child in property.Value.EnumerateArray()) yield return (child, index++);
            }
            yield break;
        }
        if (property.Name is "items" or "additionalItems" or "additionalProperties" or "unevaluatedItems" or
            "unevaluatedProperties" or "propertyNames" or "contains" or "not" or "if" or "then" or "else" or "contentSchema")
        {
            if (property.Value.ValueKind == JsonValueKind.Object) yield return (property.Value, 0);
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var child in property.Value.EnumerateArray()) yield return (child, index++);
            }
        }
    }

    private static bool TryResolveLocalReference(JsonElement root, string reference, out JsonElement schema)
    {
        schema = root;
        if (!reference.StartsWith('#')) return false;
        string fragment;
        try { fragment = Uri.UnescapeDataString(reference[1..]); }
        catch (UriFormatException) { return false; }
        if (fragment.Length == 0) return true;
        if (!fragment.StartsWith("/", StringComparison.Ordinal))
        {
            var pending = new Stack<JsonElement>();
            pending.Push(root);
            var visited = 0;
            while (pending.Count > 0 && visited++ < 10_000)
            {
                var current = pending.Pop();
                if (current.ValueKind != JsonValueKind.Object) continue;
                if (current.TryGetProperty("$anchor", out var anchor) && anchor.ValueKind == JsonValueKind.String && anchor.GetString() == fragment)
                { schema = current; return true; }
                foreach (var property in current.EnumerateObject())
                    foreach (var child in SchemaChildren(property)) pending.Push(child.Element);
            }
            return false;
        }
        foreach (var rawSegment in fragment[1..].Split('/'))
        {
            if (rawSegment.Contains('~') && System.Text.RegularExpressions.Regex.IsMatch(rawSegment, "~(?![01])")) return false;
            var segment = rawSegment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(segment, out var child)) schema = child;
            else if (schema.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) && index >= 0 && index < schema.GetArrayLength())
                schema = schema[index];
            else return false;
        }
        return schema.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False;
    }

    private static int CountJsonNodes(JsonElement root, int stopAfter)
    {
        var pending = new Stack<(JsonElement Element, int Depth)>();
        pending.Push((root, 0));
        var count = 0;
        while (pending.Count > 0)
        {
            var (current, depth) = pending.Pop();
            if (++count > stopAfter || depth > 64) return stopAfter + 1;
            if (current.ValueKind == JsonValueKind.Object)
                foreach (var property in current.EnumerateObject()) pending.Push((property.Value, depth + 1));
            else if (current.ValueKind == JsonValueKind.Array)
                foreach (var child in current.EnumerateArray()) pending.Push((child, depth + 1));
        }
        return count;
    }

    private static bool PatternsAreBounded(JsonElement schema)
    {
        var pending = new Stack<(JsonElement Element, int Depth)>();
        pending.Push((schema, 0));
        var visited = 0;
        while (pending.Count > 0)
        {
            var (current, depth) = pending.Pop();
            if (++visited > 2_000 || depth > 32) return false;
            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in current.EnumerateObject())
                {
                    if (property.Name == "pattern" && !IsBoundedPattern(property.Value)) return false;
                    if (property.Name == "patternProperties" && property.Value.ValueKind == JsonValueKind.Object &&
                        property.Value.EnumerateObject().Any(entry => !IsBoundedPattern(entry.Name))) return false;
                    switch (property.Name)
                    {
                        case "$defs": case "definitions": case "properties": case "patternProperties": case "dependentSchemas":
                            if (property.Value.ValueKind == JsonValueKind.Object)
                                foreach (var child in property.Value.EnumerateObject()) pending.Push((child.Value, depth + 1));
                            break;
                        case "items": case "prefixItems": case "additionalItems": case "additionalProperties":
                        case "unevaluatedItems": case "unevaluatedProperties": case "propertyNames": case "contains":
                        case "not": case "if": case "then": case "else": case "contentSchema":
                            if (property.Value.ValueKind == JsonValueKind.Object) pending.Push((property.Value, depth + 1));
                            else if (property.Value.ValueKind == JsonValueKind.Array)
                                foreach (var child in property.Value.EnumerateArray()) pending.Push((child, depth + 1));
                            break;
                        case "allOf": case "anyOf": case "oneOf":
                            if (property.Value.ValueKind == JsonValueKind.Array)
                                foreach (var child in property.Value.EnumerateArray()) pending.Push((child, depth + 1));
                            break;
                    }
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
                foreach (var child in current.EnumerateArray()) pending.Push((child, depth + 1));
        }
        return true;
    }

    private static bool IsBoundedPattern(JsonElement pattern)
    {
        return pattern.ValueKind == JsonValueKind.String && pattern.GetString() is { } value && IsBoundedPattern(value);
    }

    private static bool IsBoundedPattern(string value)
    {
        if (value.Length > 512) return false;
        try
        {
            // Patterns accepted by the non-backtracking engine have bounded linear matching
            // cost. JsonSchema.Net uses .NET regex; this preflight rejects constructs it cannot
            // guarantee to evaluate within the same resource bound.
            _ = new Regex(value, RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
            return true;
        }
        catch (ArgumentException) { return false; }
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
                        case "prefixItems":
                        case "additionalItems":
                        case "additionalProperties":
                        case "unevaluatedProperties":
                        case "unevaluatedItems":
                        case "propertyNames":
                        case "contains":
                        case "not":
                        case "if":
                        case "then":
                        case "else":
                        case "contentSchema":
                            if (property.Value.ValueKind == JsonValueKind.Object)
                                schemaChildren.Add(property.Value);
                            else if (property.Value.ValueKind == JsonValueKind.Array &&
                                     property.Name is "prefixItems" or "additionalItems" or "unevaluatedItems")
                                schemaChildren.AddRange(property.Value.EnumerateArray());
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
