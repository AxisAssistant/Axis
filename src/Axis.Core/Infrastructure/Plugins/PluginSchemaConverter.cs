using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Converts MCP schemas to the gateway's constrained validation contract.</summary>
internal static class PluginSchemaConverter
{
    public static ToolInputSchema ToGatewaySchema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
            throw new ArgumentException("MCP tool input schema must be an object schema.", nameof(schema));

        JsonElement properties;
        if (schema.TryGetProperty("properties", out properties))
        {
            if (properties.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("MCP schema 'properties' must be an object.", nameof(schema));
        }
        else
        {
            using var emptySchema = JsonDocument.Parse("{}");
            properties = emptySchema.RootElement.Clone();
        }

        var converted = new Dictionary<string, ToolValueType>(StringComparer.Ordinal);
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object ||
                !property.Value.TryGetProperty("type", out var propertyType) || propertyType.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"MCP tool property '{property.Name}' has a complex schema unsupported by the execution gateway.", nameof(schema));
            converted.Add(property.Name, propertyType.GetString() switch
            {
                "string" => ToolValueType.String,
                "integer" => ToolValueType.Integer,
                "number" => ToolValueType.Number,
                "boolean" => ToolValueType.Boolean,
                "object" or "array" => throw new ArgumentException($"MCP tool property '{property.Name}' has a nested schema unsupported by the execution gateway.", nameof(schema)),
                _ => throw new ArgumentException($"MCP tool property '{property.Name}' has an unsupported JSON Schema type.", nameof(schema))
            });
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var requiredElement))
        {
            if (requiredElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("MCP schema 'required' must be an array.", nameof(schema));
            foreach (var value in requiredElement.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } name || !converted.ContainsKey(name))
                    throw new ArgumentException("MCP schema 'required' entries must refer to declared properties.", nameof(schema));
                required.Add(name);
            }
        }

        var allowAdditional = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.True;
        if (additional.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            throw new ArgumentException("MCP schema has a complex additionalProperties rule unsupported by the execution gateway.", nameof(schema));
        return new ToolInputSchema(converted, required, allowAdditional);
    }
}
