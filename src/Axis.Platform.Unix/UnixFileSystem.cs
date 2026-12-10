using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Axis.Core.Contracts.Platform;
using Microsoft.Win32.SafeHandles;

namespace Axis.Platform.Unix;

/// <summary>macOS and Linux file-system behaviour for Axis.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class UnixFileSystem : IPlatformFileSystem
{
    public const UnixFileMode OwnerOnlyMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const int ENOENT = 2;
    private const int EPERM = 1;
    private const int EACCES = 13;
    private const int ENOTDIR = 20;
    private const int EISDIR = 21;
    private const ushort FileTypeMask = 0xF000;
    private const ushort RegularFileType = 0x8000;
    private const ushort SymbolicLinkType = 0xA000;

    public StringComparison PathComparison => StringComparison.Ordinal;

    /// <summary>Creates the directory with owner-only permissions (0700) and tightens an existing one.</summary>
    public void EnsurePrivateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(fullPath, OwnerOnlyMode);
        // CreateDirectory leaves an existing directory's mode alone, so tighten it explicitly and check the result.
        File.SetUnixFileMode(fullPath, OwnerOnlyMode);
        var actualMode = File.GetUnixFileMode(fullPath);
        if (actualMode != OwnerOnlyMode)
            throw new UnauthorizedAccessException(
                $"Axis data directory '{fullPath}' could not be restricted to owner-only permissions (0700).");
    }

    /// <summary>
    /// Opens the root with O_DIRECTORY | O_NOFOLLOW, then each directory beneath it with openat(2) relative to the
    /// previous directory descriptor and O_NOFOLLOW, so a component that is (or is swapped for) a symbolic link fails
    /// instead of being followed. Directories are opened search-only (O_SEARCH on macOS, O_PATH on Linux), so, as
    /// with an absolute-path open, they need search permission but not read permission. Before opening the final
    /// entry, fstatat(AT_SYMLINK_NOFOLLOW) rejects symbolic links and anything that is not a regular file (devices,
    /// named pipes, sockets, directories), so open(2) is not called on an entry that is already one of those and
    /// may have open side effects. The check and the open are two lookups of the same name, so this is best effort:
    /// an entry swapped in between the two is still opened. For that case the open uses O_NONBLOCK | O_NOFOLLOW |
    /// O_NOCTTY | O_CLOEXEC (a named pipe does not block, a link is not followed, a terminal does not become the
    /// controlling terminal) and fstat on the opened descriptor rejects anything that is not a regular file, so its
    /// content is never returned; only the side effect of the open itself cannot be prevented. Links in the root's
    /// own ancestors are followed: the root is the configured trust boundary.
    /// </summary>
    public RegularFileOpenResult OpenRegularFileForRead(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(relativePath);
        if (CurrentOpenFlags() is not { } flags)
            // No verified flag values and stat layout for this OS or architecture: refuse rather than read without the checks.
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);
        if (SplitComponents(relativePath) is not { Length: > 0 } components)
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.Failed);

        // O_NOFOLLOW does not apply to a path that ends in a separator, so trim it: "/x/link/" would be followed.
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var directoryFlags = flags.SearchOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec;
        var rootFd = UnixOpen(rootPath, directoryFlags);
        if (rootFd < 0)
            return RegularFileOpenResult.Rejected(
                MapErrno(Marshal.GetLastPInvokeError(), flags, () => IsSymbolicLink(rootPath)));

        var directory = new SafeFileHandle(rootFd, ownsHandle: true);
        SafeFileHandle? file = null;
        try
        {
            for (var index = 0; index < components.Length - 1; index++)
            {
                var name = components[index];
                var childFd = OpenAt(directory, name, directoryFlags);
                if (childFd < 0)
                    return RegularFileOpenResult.Rejected(
                        MapErrno(Marshal.GetLastPInvokeError(), flags, () => IsSymbolicLinkAt(directory, name)));
                directory.Dispose();
                directory = new SafeFileHandle(childFd, ownsHandle: true);
            }

            var fileName = components[^1];
            if (CheckRegularFileAt(directory, fileName, flags) is { } rejection)
                return RegularFileOpenResult.Rejected(rejection);

            var fileFd = OpenAt(
                directory,
                fileName,
                flags.NonBlock | flags.NoFollow | flags.NoCtty | flags.CloseOnExec);
            if (fileFd < 0)
                return RegularFileOpenResult.Rejected(MapErrno(Marshal.GetLastPInvokeError(), flags, static () => false));
            file = new SafeFileHandle(fileFd, ownsHandle: true);
            if (!IsRegularFileDescriptor(fileFd, flags))
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);

            var stream = new FileStream(file, FileAccess.Read, 16 * 1024, isAsync: false);
            file = null;
            return RegularFileOpenResult.Opened(stream);
        }
        finally
        {
            file?.Dispose();
            directory.Dispose();
        }
    }

    /// <summary>
    /// open(2)/fstatat(2) flag values, ELOOP and the byte offset of st_mode in struct stat for one OS and
    /// architecture. <paramref name="SearchOnly"/> opens a directory for lookups only, without needing read
    /// permission on it.
    /// </summary>
    internal sealed record OpenFlags(
        int NonBlock,
        int NoFollow,
        int NoCtty,
        int Directory,
        int SearchOnly,
        int CloseOnExec,
        int AtSymlinkNoFollow,
        int Eloop,
        int StatModeOffset);

    private static OpenFlags? CurrentOpenFlags()
    {
        if (OperatingSystem.IsMacOS())
            return MacOsOpenFlags;
        if (OperatingSystem.IsLinux())
            return LinuxOpenFlags(RuntimeInformation.ProcessArchitecture);
        return null;
    }

    // macOS (Darwin, sys/fcntl.h): O_NONBLOCK=0x4, O_NOFOLLOW=0x100, O_NOCTTY=0x20000, O_DIRECTORY=0x100000,
    // O_EXEC=0x40000000 (O_SEARCH is O_EXEC | O_DIRECTORY), O_CLOEXEC=0x1000000, AT_SYMLINK_NOFOLLOW=0x20; ELOOP=62.
    // st_mode is at byte offset 4 of the 144-byte struct stat on both Arm64 and x64.
    internal static readonly OpenFlags MacOsOpenFlags = new(
        NonBlock: 0x0004,
        NoFollow: 0x0100,
        NoCtty: 0x20000,
        Directory: 0x100000,
        SearchOnly: 0x40000000,
        CloseOnExec: 0x1000000,
        AtSymlinkNoFollow: 0x0020,
        Eloop: 62,
        StatModeOffset: 4);

    /// <summary>
    /// Linux flag values. O_NONBLOCK (0x800), O_NOCTTY (0x100), O_PATH (0x200000), O_CLOEXEC (0x80000) and
    /// AT_SYMLINK_NOFOLLOW (0x100, include/uapi/linux/fcntl.h) are shared, but O_NOFOLLOW and O_DIRECTORY are
    /// 0x20000 and 0x10000 on x64 (include/uapi/asm-generic/fcntl.h) and 0x8000 and 0x4000 on Arm64
    /// (arch/arm64/include/uapi/asm/fcntl.h), where 0x10000 is O_DIRECT and 0x20000 is O_LARGEFILE. ELOOP is 40.
    /// st_mode is at byte offset 24 of struct stat on x64 and 16 on Arm64. Other architectures return null and are
    /// refused.
    /// </summary>
    internal static OpenFlags? LinuxOpenFlags(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new(
            NonBlock: 0x0800,
            NoFollow: 0x20000,
            NoCtty: 0x0100,
            Directory: 0x10000,
            SearchOnly: 0x200000,
            CloseOnExec: 0x80000,
            AtSymlinkNoFollow: 0x0100,
            Eloop: 40,
            StatModeOffset: 24),
        Architecture.Arm64 => new(
            NonBlock: 0x0800,
            NoFollow: 0x8000,
            NoCtty: 0x0100,
            Directory: 0x4000,
            SearchOnly: 0x200000,
            CloseOnExec: 0x80000,
            AtSymlinkNoFollow: 0x0100,
            Eloop: 40,
            StatModeOffset: 16),
        _ => null
    };

    /// <summary>Splits a relative path into names, or null when it is rooted or has an empty, "." or ".." component.</summary>
    private static string[]? SplitComponents(string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
            return null;
        var components = relativePath.Split(Path.DirectorySeparatorChar);
        return components.Any(component => component is "" or "." or ".." || component.Contains('\0'))
            ? null
            : components;
    }

    /// <summary>
    /// Maps errno to a status. macOS and Linux both report ENOTDIR, not ELOOP, when O_DIRECTORY | O_NOFOLLOW meets a
    /// symbolic link, so ENOTDIR asks <paramref name="isSymbolicLink"/> whether to report the refusal as a link. The
    /// open has already failed, so this only chooses the message.
    /// </summary>
    private static RegularFileOpenStatus MapErrno(int errno, OpenFlags flags, Func<bool> isSymbolicLink) => errno switch
    {
        ENOENT => RegularFileOpenStatus.NotFound,
        ENOTDIR => isSymbolicLink() ? RegularFileOpenStatus.LinkDenied : RegularFileOpenStatus.NotFound,
        EPERM or EACCES => RegularFileOpenStatus.AccessDenied,
        EISDIR => RegularFileOpenStatus.NotRegularFile,
        _ when errno == flags.Eloop => RegularFileOpenStatus.LinkDenied,
        _ => RegularFileOpenStatus.Failed
    };

    private static int OpenAt(SafeFileHandle directory, string name, int flags)
    {
        var fd = UnixOpenAt((int)directory.DangerousGetHandle(), name, flags);
        GC.KeepAlive(directory);
        return fd;
    }

    // readlink succeeds only on a symbolic link (EINVAL otherwise); the target is not used.
    private static bool IsSymbolicLink(string path) => UnixReadLink(path, new byte[1], 1) >= 0;

    private static bool IsSymbolicLinkAt(SafeFileHandle directory, string name)
    {
        var isLink = UnixReadLinkAt((int)directory.DangerousGetHandle(), name, new byte[1], 1) >= 0;
        GC.KeepAlive(directory);
        return isLink;
    }

    /// <summary>
    /// Inspects the final entry with fstatat(AT_SYMLINK_NOFOLLOW) before openat(2) so devices, named pipes, sockets,
    /// directories and symbolic links are rejected without calling open(2) on them. Returns null for a regular file.
    /// The entry can still change before the open, so the caller checks the opened descriptor again.
    /// </summary>
    private static RegularFileOpenStatus? CheckRegularFileAt(SafeFileHandle directory, string name, OpenFlags flags)
    {
        Span<byte> statBuffer = stackalloc byte[256];
        var dirfd = (int)directory.DangerousGetHandle();
        var status = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacOsFstatAtInode64(dirfd, name, ref MemoryMarshal.GetReference(statBuffer), flags.AtSymlinkNoFollow)
            : UnixFstatAt(dirfd, name, ref MemoryMarshal.GetReference(statBuffer), flags.AtSymlinkNoFollow);
        var errno = status == 0 ? 0 : Marshal.GetLastPInvokeError();
        GC.KeepAlive(directory);
        if (status != 0)
            return MapErrno(errno, flags, static () => false);

        return ClassifyFileMode(ReadStatMode(statBuffer, flags));
    }

    internal static RegularFileOpenStatus? ClassifyFileMode(ushort mode) => (mode & FileTypeMask) switch
    {
        RegularFileType => null,
        SymbolicLinkType => RegularFileOpenStatus.LinkDenied,
        _ => RegularFileOpenStatus.NotRegularFile
    };

    private static ushort ReadStatMode(ReadOnlySpan<byte> statBuffer, OpenFlags flags) =>
        MemoryMarshal.Read<ushort>(statBuffer[flags.StatModeOffset..]);

    private static bool IsRegularFileDescriptor(int fd, OpenFlags flags)
    {
        // Large enough for struct stat on every supported OS and architecture (144 bytes on macOS and Linux x64,
        // 128 on Linux Arm64). st_mode is 16 bits on macOS and 32 on Linux; the file-type bits are in the low 16,
        // and all supported architectures are little-endian.
        Span<byte> statBuffer = stackalloc byte[256];
        var status = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacOsFstatInode64(fd, ref MemoryMarshal.GetReference(statBuffer))
            : UnixFstat(fd, ref MemoryMarshal.GetReference(statBuffer));
        if (status != 0)
            return false;
        return (ReadStatMode(statBuffer, flags) & FileTypeMask) == RegularFileType;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int UnixOpenAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint UnixReadLink([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, byte[] buffer, nint size);

    [DllImport("libc", EntryPoint = "readlinkat", SetLastError = true)]
    private static extern nint UnixReadLinkAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, byte[] buffer, nint size);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int UnixFstat(int fd, ref byte statBuffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacOsFstatInode64(int fd, ref byte statBuffer);

    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
    private static extern int UnixFstatAt(
        int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, ref byte statBuffer, int flags);

    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
    private static extern int MacOsFstatAtInode64(
        int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, ref byte statBuffer, int flags);
}
