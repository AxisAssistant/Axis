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
    /// Opens <paramref name="relativePath"/> beneath <paramref name="root"/> for reading only if it is a regular file.
    /// The root itself and every component beneath it are opened without following a symbolic link, junction or
    /// other reparse point, walking from directory handles rather than re-resolving an absolute path. A component
    /// swapped for a link after any earlier check therefore cannot redirect the open outside the root; it is refused
    /// with <see cref="RegularFileOpenStatus.LinkDenied"/> (or another rejection). The regular-file check is made on
    /// the opened handle, so a named pipe, device or directory is never read, and opening must not block on a named
    /// pipe. An implementation that cannot open exactly the object it checked may refuse with
    /// <see cref="RegularFileOpenStatus.DirectoryWritableByOthers"/> when another user could replace the entry in
    /// between. Components may not be empty, "." or "..". The caller owns <see cref="RegularFileOpenResult.Stream"/>
    /// when the status is <see cref="RegularFileOpenStatus.Opened"/>. Implementations may also throw
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    RegularFileOpenResult OpenRegularFileForRead(string root, string relativePath);
}

public enum RegularFileOpenStatus
{
    Opened,
    NotFound,
    AccessDenied,
    NotRegularFile,
    LinkDenied,
    /// <summary>Another user could replace the file in its directory, so it is not opened.</summary>
    DirectoryWritableByOthers,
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
