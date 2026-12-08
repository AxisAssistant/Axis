using Microsoft.Data.Sqlite;

namespace Axis.Core.Infrastructure.Sqlite;

/// <summary>Shared SQLite connection, directory permission, and WAL configuration helpers.</summary>
internal static class SqliteDatabase
{
    public const int BusyTimeoutMilliseconds = 5_000;
    private const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static string PrepareDatabasePath(string databasePath, string storeDisplayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is not null)
            EnsureOwnerOnlyDirectory(parent, storeDisplayName);
        return fullPath;
    }

    public static string CreateConnectionString(string fullDatabasePath) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = fullDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

    public static SqliteConnection OpenConnection(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA busy_timeout = {BusyTimeoutMilliseconds};";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public static void EnableWalMode(SqliteConnection connection)
    {
        // journal_mode = WAL persists on the database file; synchronous remains SQLite's default FULL for durability.
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode = WAL;";
        pragma.ExecuteScalar();
    }

    private static void EnsureOwnerOnlyDirectory(string directory, string storeDisplayName)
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
                $"{storeDisplayName} data directory '{directory}' could not be restricted to owner-only permissions (0700).");
    }
}
