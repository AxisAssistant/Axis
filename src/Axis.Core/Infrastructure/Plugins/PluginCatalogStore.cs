using Axis.Core.Contracts.Plugins;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Durable local catalog of installed plugin manifests and their user-approved grants.</summary>
public sealed class PluginCatalogStore : IPluginRegistry, IPluginGrantStore
{
    private const UnixFileMode OwnerOnlyDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Action<string>? _onCorruptEntry;

    public PluginCatalogStore(string databasePath, Action<string>? onCorruptEntry = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _onCorruptEntry = onCorruptEntry;
        var fullPath = Path.GetFullPath(databasePath);
        var parent = Path.GetDirectoryName(fullPath) ?? throw new ArgumentException("Database path must have a parent directory.", nameof(databasePath));
        Directory.CreateDirectory(parent);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(parent, OwnerOnlyDirectoryMode);
        if ((File.Exists(fullPath) || Directory.Exists(fullPath)) &&
            (File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Plugin catalog must be a regular file.");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS plugins (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                manifest_json TEXT NOT NULL,
                grants_json TEXT NOT NULL DEFAULT '[]',
                updated_utc TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public IReadOnlyList<PluginManifest> ListInstalled()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, manifest_json FROM plugins ORDER BY id COLLATE NOCASE;";
        using var reader = command.ExecuteReader();
        var manifests = new List<PluginManifest>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            try { manifests.Add(PluginManifestJson.Deserialize(reader.GetString(1))); }
            catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException)
            { ReportCorruptEntry(id, exception); }
        }
        return manifests;
    }

    public bool TryGet(string pluginId, out PluginManifest? manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT manifest_json FROM plugins WHERE id = $id;";
        command.Parameters.AddWithValue("$id", pluginId);
        var json = command.ExecuteScalar() as string;
        if (json is null) { manifest = null; return false; }
        try
        {
            manifest = PluginManifestJson.Deserialize(json);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException)
        {
            ReportCorruptEntry(pluginId, exception);
            manifest = null;
            return false;
        }
    }

    /// <summary>Checks installation by catalog key without deserializing a possibly corrupt manifest.</summary>
    public bool ContainsInstalled(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM plugins WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", pluginId);
        return command.ExecuteScalar() is not null;
    }

    public bool TryGetInstalledId(string pluginId, out string? installedId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM plugins WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", pluginId);
        installedId = command.ExecuteScalar() as string;
        return installedId is not null;
    }

    public IReadOnlyList<PluginPermissionGrant> GetGrants(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT grants_json FROM plugins WHERE id = $id;";
        command.Parameters.AddWithValue("$id", pluginId);
        var json = command.ExecuteScalar() as string;
        if (json is null) return Array.Empty<PluginPermissionGrant>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.EnumerateArray().Any(item =>
                    item.ValueKind != JsonValueKind.Object || !item.EnumerateObject().Any(property => string.Equals(property.Name, "Risk", StringComparison.OrdinalIgnoreCase))))
                throw new JsonException("Saved plugin grants must include an explicit Risk for each entry.");
            var grants = System.Text.Json.JsonSerializer.Deserialize<PluginPermissionGrant[]>(json) ?? Array.Empty<PluginPermissionGrant>();
            if (grants.Any(grant => grant is null || string.IsNullOrWhiteSpace(grant.Scope)))
                throw new JsonException("Saved plugin grants contain an invalid entry.");
            return grants;
        }
        catch (JsonException exception)
        {
            ReportCorruptEntry(pluginId, exception);
            return Array.Empty<PluginPermissionGrant>();
        }
    }

    public async Task RegisterAsync(PluginManifest manifest, CancellationToken cancellationToken)
    {
        PluginManifestValidator.Validate(manifest);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO plugins (id, manifest_json, grants_json, updated_utc) VALUES ($id, $manifest, '[]', $updated);";
            command.Parameters.AddWithValue("$id", manifest.Id);
            command.Parameters.AddWithValue("$manifest", PluginManifestJson.Serialize(manifest));
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        finally { _writeGate.Release(); }
    }

    public async Task SaveInstallationAsync(PluginManifest manifest, IReadOnlyCollection<PluginPermissionGrant> grants, CancellationToken cancellationToken)
    {
        PluginManifestValidator.Validate(manifest);
        ArgumentNullException.ThrowIfNull(grants);
        if (grants.Any(grant => grant is null)) throw new ArgumentException("Grants must not contain null entries.", nameof(grants));
        var permissionDecision = PluginPermissionEvaluator.EvaluateInstallation(manifest.Id, manifest.RequiredPermissions, grants);
        if (permissionDecision.IsProhibited || permissionDecision.RequiresUserApproval)
            throw new UnauthorizedAccessException("The saved grants do not cover all plugin permissions.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO plugins (id, manifest_json, grants_json, updated_utc)
                VALUES ($id, $manifest, $grants, $updated)
                ON CONFLICT(id) DO UPDATE SET manifest_json = excluded.manifest_json,
                    grants_json = excluded.grants_json, updated_utc = excluded.updated_utc;
                """;
            command.Parameters.AddWithValue("$id", manifest.Id);
            command.Parameters.AddWithValue("$manifest", PluginManifestJson.Serialize(manifest));
            command.Parameters.AddWithValue("$grants", System.Text.Json.JsonSerializer.Serialize(grants));
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        finally { _writeGate.Release(); }
    }

    public async Task<bool> UnregisterAsync(string pluginId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM plugins WHERE id = $id;";
            command.Parameters.AddWithValue("$id", pluginId);
            return command.ExecuteNonQuery() > 0;
        }
        finally { _writeGate.Release(); }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private void ReportCorruptEntry(string pluginId, Exception exception)
    {
        try { _onCorruptEntry?.Invoke($"Ignoring unreadable plugin catalog entry '{pluginId}': {exception.Message}"); }
        catch { }
    }
}
