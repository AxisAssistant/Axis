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

    public static PluginManifest Deserialize(string json) =>
        JsonSerializer.Deserialize<PluginManifest>(json, Options) ?? throw new JsonException("Plugin manifest was empty.");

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
