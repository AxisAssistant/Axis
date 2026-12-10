using System.Text.Json;
using System.Text.Json.Serialization;
using Axis.Core.Contracts.Plugins;
using Axis.Core.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Stores user-installed plugin launch settings and OS grants in Axis's private data database.</summary>
public sealed class SqlitePluginRegistry : IPluginRegistry
{
    private readonly string _connectionString;
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public SqlitePluginRegistry(string databasePath)
    {
        var fullPath = SqliteDatabase.PrepareDatabasePath(databasePath, "Plugin registry");
        _connectionString = SqliteDatabase.CreateConnectionString(fullPath);
        using var connection = Open();
        SqliteDatabase.EnableWalMode(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS plugins (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                manifest_json TEXT NOT NULL,
                grants_json TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<PluginManifest> ListInstalled()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT manifest_json FROM plugins ORDER BY id COLLATE NOCASE;";
        using var reader = command.ExecuteReader();
        var manifests = new List<PluginManifest>();
        while (reader.Read())
            manifests.Add(JsonSerializer.Deserialize<PluginManifest>(reader.GetString(0), JsonOptions)
                ?? throw new InvalidDataException("Plugin registry contains an empty manifest."));
        return manifests;
    }

    public bool TryGet(string pluginId, out PluginManifest? manifest, out IReadOnlyList<PluginResourceGrant>? grants)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT manifest_json, grants_json FROM plugins WHERE id = $id;";
        command.Parameters.AddWithValue("$id", pluginId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            manifest = null;
            grants = null;
            return false;
        }
        manifest = JsonSerializer.Deserialize<PluginManifest>(reader.GetString(0), JsonOptions)
            ?? throw new InvalidDataException("Plugin registry contains an empty manifest.");
        grants = JsonSerializer.Deserialize<List<PluginResourceGrant>>(reader.GetString(1), JsonOptions)
            ?? throw new InvalidDataException("Plugin registry contains empty resource grants.");
        PluginResourceGrantEvaluator.Validate(grants);
        return true;
    }

    IReadOnlyList<PluginManifest> IPluginRegistry.ListInstalled() => ListInstalled();
    bool IPluginRegistry.TryGet(string pluginId, out PluginManifest? manifest, out IReadOnlyList<PluginResourceGrant>? resourceGrants) =>
        TryGet(pluginId, out manifest, out resourceGrants);
    Task IPluginRegistry.RegisterAsync(PluginManifest manifest, IReadOnlyCollection<PluginResourceGrant> resourceGrants, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Register(manifest, resourceGrants);
        return Task.CompletedTask;
    }
    Task<bool> IPluginRegistry.UnregisterAsync(string pluginId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Unregister(pluginId));
    }

    public void Register(PluginManifest manifest, IReadOnlyCollection<PluginResourceGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(grants);
        PluginManifestValidator.Validate(manifest);
        PluginResourceGrantEvaluator.Validate(grants);

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO plugins (id, manifest_json, grants_json) VALUES ($id, $manifest, $grants)
            ON CONFLICT(id) DO UPDATE SET manifest_json = excluded.manifest_json, grants_json = excluded.grants_json;
            """;
        command.Parameters.AddWithValue("$id", manifest.Id);
        command.Parameters.AddWithValue("$manifest", JsonSerializer.Serialize(manifest, JsonOptions));
        command.Parameters.AddWithValue("$grants", JsonSerializer.Serialize(grants, JsonOptions));
        command.ExecuteNonQuery();
    }

    public bool Unregister(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM plugins WHERE id = $id;";
        command.Parameters.AddWithValue("$id", pluginId);
        return command.ExecuteNonQuery() > 0;
    }

    private SqliteConnection Open() => SqliteDatabase.OpenConnection(_connectionString);

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
