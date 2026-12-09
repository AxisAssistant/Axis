namespace Axis.Core.Contracts.Platform;

/// <summary>
/// File-system behaviour that differs between operating systems. Axis.Core calls this contract and never branches on
/// the OS itself; each platform project implements it.
/// </summary>
public interface IPlatformFileSystem
{
    /// <summary>How two paths are compared on this OS (case-insensitive on Windows, ordinal elsewhere).</summary>
    StringComparison PathComparison { get; }

    /// <summary>
    /// Creates <paramref name="path"/> (and any missing parents) if needed and restricts it to the current user,
    /// tightening an existing directory that is more open. Throws <see cref="UnauthorizedAccessException"/> when the
    /// restriction cannot be applied, so Axis never stores data in a directory other users can read.
    /// </summary>
    void EnsurePrivateDirectory(string path);

    /// <summary>
    /// Opens <paramref name="path"/> for reading only if it is a regular file, checked on the opened handle so a
    /// named pipe, device, directory or link swapped in after an earlier check is never read. Opening must not
    /// block on a named pipe. The caller owns <see cref="RegularFileOpenResult.Stream"/> when the status is
    /// <see cref="RegularFileOpenStatus.Opened"/>. Implementations may also throw <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    RegularFileOpenResult OpenRegularFileForRead(string path);
}

public enum RegularFileOpenStatus
{
    Opened,
    NotFound,
    AccessDenied,
    NotRegularFile,
    LinkDenied,
    Failed
}

public sealed record RegularFileOpenResult(RegularFileOpenStatus Status, FileStream? Stream = null)
{
    public static RegularFileOpenResult Opened(FileStream stream) =>
        new(RegularFileOpenStatus.Opened, stream ?? throw new ArgumentNullException(nameof(stream)));

    public static RegularFileOpenResult Rejected(RegularFileOpenStatus status) =>
        status == RegularFileOpenStatus.Opened
            ? throw new ArgumentException("Use Opened for a successful open.", nameof(status))
            : new(status);
}
