using System.Text;
using Axis.Core.Infrastructure.Sqlite;

namespace Axis.Core.Infrastructure;

/// <summary>
/// Exclusive per-data-directory process lock using OS-enforced file sharing semantics.
/// Prevents two Axis instances from mutating the same task state or double-running recurring schedules.
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    public const string LockFileName = ".axis.lock";
    private const int Win32SharingViolation = unchecked((int)0x80070020);
    private const int Win32LockViolation = unchecked((int)0x80070021);
    private const int PosixEAgainLinux = 11;
    private const int PosixEAgainMacOs = 35;
    private FileStream? _stream;

    private SingleInstanceLock(FileStream stream, string lockFilePath)
    {
        _stream = stream;
        LockFilePath = lockFilePath;
    }

    public string LockFilePath { get; }

    public static bool TryAcquire(string dataDirectory, out SingleInstanceLock? instanceLock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var fullDirectory = Path.GetFullPath(dataDirectory);
        var lockPath = SqliteDatabase.PrepareDatabasePath(Path.Combine(fullDirectory, LockFileName), "Axis");

        FileStream stream;
        try
        {
            stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException exception) when (IsLockContention(exception))
        {
            instanceLock = null;
            return false;
        }

        // Any I/O error after acquiring the exclusive handle (for example, disk full) is surfaced to the caller.
        try
        {
            stream.SetLength(0);
            using (var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.WriteLine(Environment.ProcessId);
                writer.Flush();
            }
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        instanceLock = new SingleInstanceLock(stream, lockPath);
        return true;
    }

    /// <summary>
    /// True only for the error codes .NET reports when another process holds the file: a sharing or lock
    /// violation on Windows, and EAGAIN/EWOULDBLOCK from the advisory lock on Linux and macOS. The message is not
    /// inspected: it contains the path, which always ends in ".axis.lock", so matching on words such as "lock"
    /// would report every failure as a second instance.
    /// </summary>
    internal static bool IsLockContention(IOException exception) =>
        exception.HResult is Win32SharingViolation or Win32LockViolation or PosixEAgainLinux or PosixEAgainMacOs;

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        stream?.Dispose();
    }
}
