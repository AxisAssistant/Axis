using System.Text.Json;
using System.Text.Json.Serialization;
using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>JSON reader for user-authored plugin manifests.</summary>
public static class PluginManifestJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(), new ReadOnlyStringSetConverter() }
    };

    public static PluginManifest Deserialize(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Plugin manifest must be a JSON object.");
        RequireRiskFields(root, "RequiredPermissions");
        RequireRiskFields(root, "ToolClassifications");
        var manifest = JsonSerializer.Deserialize<PluginManifest>(json, Options) ?? throw new JsonException("Plugin manifest was empty.");
        try { PluginManifestValidator.Validate(manifest); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        { throw new JsonException("Plugin manifest did not pass validation.", exception); }
        return manifest;
    }

    private static void RequireRiskFields(JsonElement root, string arrayName)
    {
        if (!TryGetPropertyIgnoreCase(root, arrayName, out var entries) || entries.ValueKind == JsonValueKind.Null)
            return;
        if (entries.ValueKind != JsonValueKind.Array)
            throw new JsonException($"Plugin manifest '{arrayName}' must be an array.");
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !TryGetPropertyIgnoreCase(entry, "Risk", out var risk) || risk.ValueKind != JsonValueKind.String)
                throw new JsonException($"Every entry in '{arrayName}' must specify Risk as a named string value.");
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        value = default;
        return false;
    }

    public static string Serialize(PluginManifest manifest) => JsonSerializer.Serialize(manifest, Options);

    private sealed class ReadOnlyStringSetConverter : JsonConverter<IReadOnlySet<string>>
    {
        public override IReadOnlySet<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("Expected an array of strings.");
            var values = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } value)
                    throw new JsonException("Expected a string value.");
                values.Add(value);
            }
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("Unterminated string array.");
            return values;
        }

        public override void Write(Utf8JsonWriter writer, IReadOnlySet<string> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value) writer.WriteStringValue(item);
            writer.WriteEndArray();
        }
    }
}
