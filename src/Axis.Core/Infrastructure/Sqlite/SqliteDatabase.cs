using Microsoft.Data.Sqlite;

namespace Axis.Core.Infrastructure.Sqlite;

/// <summary>Shared SQLite connection and WAL configuration helpers.</summary>
internal static class SqliteDatabase
{
    public const int BusyTimeoutMilliseconds = 5_000;

    /// <summary>
    /// Resolves the database path and checks that its directory exists. The directory is not created here: the host
    /// creates it through <see cref="Contracts.Platform.IPlatformFileSystem.EnsurePrivateDirectory"/>, which restricts it to the current user
    /// in the way the OS supports, so a store never silently creates a directory other users can read.
    /// </summary>
    public static string PrepareDatabasePath(string databasePath, string storeDisplayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is not null && !Directory.Exists(parent))
            throw new DirectoryNotFoundException(
                $"{storeDisplayName} data directory '{parent}' does not exist. Create it with IPlatformFileSystem.EnsurePrivateDirectory first.");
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
}
