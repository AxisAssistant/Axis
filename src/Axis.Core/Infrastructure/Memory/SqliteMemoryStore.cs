using Axis.Core.Contracts;
using Microsoft.Data.Sqlite;
using System.Text.RegularExpressions;

namespace Axis.Core.Infrastructure.Memory;

/// <summary>Durable local store for user-selected facts and workflows. Does not store conversation turns.</summary>
public sealed class SqliteMemoryStore : IMemoryStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaxContentLength = 4_000;
    private const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly HashSet<string> CommonQueryWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "am", "an", "and", "are", "at", "can", "could", "for", "how", "i", "in", "is", "it",
        "me", "my", "of", "on", "or", "please", "the", "to", "we", "what", "you"
    };
    private readonly string _connectionString;

    public SqliteMemoryStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is not null)
            EnsureDirectory(parent);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        EnsureSchema();
    }

    public MemoryEntry Add(MemoryCategory category, string content)
    {
        Validate(category, content);
        var now = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO memories (category, content, created_utc, updated_utc)
            VALUES ($category, $content, $created, $updated);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$category", category.ToString());
        command.Parameters.AddWithValue("$content", content.Trim());
        command.Parameters.AddWithValue("$created", now.ToString("O"));
        command.Parameters.AddWithValue("$updated", now.ToString("O"));
        var id = (long)command.ExecuteScalar()!;
        return new(id, category, content.Trim(), now, now);
    }

    public IReadOnlyList<MemoryEntry> Search(string query, int limit = 8)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ValidateLimit(limit);
        var terms = Regex.Matches(query, @"[\p{L}\p{N}]+")
            .Select(match => match.Value)
            .Where(term => term.Length >= 2 && !CommonQueryWords.Contains(term))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        if (terms.Length == 0)
            return Array.Empty<MemoryEntry>();

        using var connection = Open();
        using var command = connection.CreateCommand();
        var predicates = new List<string>();
        for (var i = 0; i < terms.Length; i++)
        {
            var parameter = $"$term{i}";
            predicates.Add($"instr(lower(content), lower({parameter})) > 0");
            command.Parameters.AddWithValue(parameter, terms[i]);
        }
        command.CommandText = $"""
            SELECT id, category, content, created_utc, updated_utc
            FROM memories
            WHERE {string.Join(" OR ", predicates)}
            ORDER BY updated_utc DESC, id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return ReadEntries(command);
    }

    public IReadOnlyList<MemoryEntry> List(int limit = 100)
    {
        ValidateLimit(limit);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, category, content, created_utc, updated_utc
            FROM memories
            ORDER BY updated_utc DESC, id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        return ReadEntries(command);
    }

    public MemoryEntry? Update(long id, string content)
    {
        ValidateContent(content);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE memories SET content = $content, updated_utc = $updated WHERE id = $id;";
            update.Parameters.AddWithValue("$content", content.Trim());
            update.Parameters.AddWithValue("$updated", now.ToString("O"));
            update.Parameters.AddWithValue("$id", id);
            if (update.ExecuteNonQuery() == 0)
                return null;
        }

        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT id, category, content, created_utc, updated_utc FROM memories WHERE id = $id;";
        select.Parameters.AddWithValue("$id", id);
        using var reader = select.ExecuteReader();
        var result = reader.Read() ? ReadEntry(reader) : null;
        transaction.Commit();
        return result;
    }

    public bool Delete(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM memories WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    private static void EnsureDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }

        Directory.CreateDirectory(directory, OwnerOnlyDirectoryMode);
        File.SetUnixFileMode(directory, OwnerOnlyDirectoryMode);
        var actualMode = File.GetUnixFileMode(directory);
        if (actualMode != OwnerOnlyDirectoryMode)
            throw new UnauthorizedAccessException(
                $"Memory data directory '{directory}' could not be restricted to owner-only permissions (0700).");
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private void EnsureSchema()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version > CurrentSchemaVersion)
            throw new InvalidOperationException($"Memory database schema {version} is newer than supported schema {CurrentSchemaVersion}.");
        if (version == CurrentSchemaVersion)
            return;

        using var transaction = connection.BeginTransaction();
        using var create = connection.CreateCommand();
        create.Transaction = transaction;
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS memories (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                category TEXT NOT NULL,
                content TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_memories_updated_utc ON memories(updated_utc DESC);
            PRAGMA user_version = 1;
            """;
        create.ExecuteNonQuery();
        transaction.Commit();
    }

    private static IReadOnlyList<MemoryEntry> ReadEntries(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var items = new List<MemoryEntry>();
        while (reader.Read())
            items.Add(ReadEntry(reader));
        return items;
    }

    private static MemoryEntry ReadEntry(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        Enum.Parse<MemoryCategory>(reader.GetString(1)),
        reader.GetString(2),
        DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture));

    private static void Validate(MemoryCategory category, string content)
    {
        if (!Enum.IsDefined(category))
            throw new ArgumentOutOfRangeException(nameof(category));
        ValidateContent(content);
    }

    private static void ValidateContent(string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (content.Trim().Length > MaxContentLength)
            throw new ArgumentException($"Memory content cannot exceed {MaxContentLength} characters.", nameof(content));
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be between 1 and 500.");
    }
}
