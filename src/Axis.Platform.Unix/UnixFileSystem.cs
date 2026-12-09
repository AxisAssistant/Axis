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
    /// instead of being followed. The file is opened the same way with O_NONBLOCK (a named pipe does not block) and
    /// checked with fstat on the opened descriptor. Links in the root's own ancestors are followed: the root is the
    /// configured trust boundary.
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

        var rootPath = Path.GetFullPath(root);
        var rootFd = UnixOpen(rootPath, flags.Directory | flags.NoFollow | flags.CloseOnExec);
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
                var childFd = OpenAt(directory, name, flags.Directory | flags.NoFollow | flags.CloseOnExec);
                if (childFd < 0)
                    return RegularFileOpenResult.Rejected(
                        MapErrno(Marshal.GetLastPInvokeError(), flags, () => IsSymbolicLinkAt(directory, name)));
                directory.Dispose();
                directory = new SafeFileHandle(childFd, ownsHandle: true);
            }

            var fileFd = OpenAt(directory, components[^1], flags.NonBlock | flags.NoFollow | flags.CloseOnExec);
            if (fileFd < 0)
                return RegularFileOpenResult.Rejected(MapErrno(Marshal.GetLastPInvokeError(), flags, static () => false));
            file = new SafeFileHandle(fileFd, ownsHandle: true);
            if (!flags.IsRegularFile(fileFd))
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

    /// <summary>open(2) flag values, ELOOP and the regular-file check for one OS and architecture.</summary>
    internal sealed record OpenFlags(int NonBlock, int NoFollow, int Directory, int CloseOnExec, int Eloop, Func<int, bool> IsRegularFile);

    private static OpenFlags? CurrentOpenFlags()
    {
        if (OperatingSystem.IsMacOS())
            return MacOsOpenFlags;
        if (OperatingSystem.IsLinux())
            return LinuxOpenFlags(RuntimeInformation.ProcessArchitecture);
        return null;
    }

    // macOS (Darwin, sys/fcntl.h): O_NONBLOCK=0x4, O_NOFOLLOW=0x100, O_DIRECTORY=0x100000, O_CLOEXEC=0x1000000; ELOOP=62.
    private static readonly OpenFlags MacOsOpenFlags = new(0x0004, 0x0100, 0x100000, 0x1000000, 62, IsMacOsRegularFileDescriptor);

    /// <summary>
    /// Linux flag values. O_NONBLOCK (0x800) and O_CLOEXEC (0x80000) are shared, but O_NOFOLLOW and O_DIRECTORY are
    /// 0x20000 and 0x10000 on x64 (include/uapi/asm-generic/fcntl.h) and 0x8000 and 0x4000 on Arm64
    /// (arch/arm64/include/uapi/asm/fcntl.h), where 0x10000 is O_DIRECT and 0x20000 is O_LARGEFILE. ELOOP is 40.
    /// Other architectures return null and are refused.
    /// </summary>
    internal static OpenFlags? LinuxOpenFlags(Architecture architecture) => architecture switch
    {
        // Linux struct stat: st_mode (uint32) is at byte offset 24 on x64 and 16 on Arm64.
        Architecture.X64 => new(0x0800, 0x20000, 0x10000, 0x80000, 40, fd => IsLinuxRegularFileDescriptor(fd, 24)),
        Architecture.Arm64 => new(0x0800, 0x8000, 0x4000, 0x80000, 40, fd => IsLinuxRegularFileDescriptor(fd, 16)),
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

    private static bool IsMacOsRegularFileDescriptor(int fd)
    {
        // macOS struct stat is 144 bytes; st_mode (uint16) is at byte offset 4 on both Arm64 and x64.
        Span<byte> statBuffer = stackalloc byte[144];
        var status = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacOsFstatInode64(fd, ref MemoryMarshal.GetReference(statBuffer))
            : UnixFstat(fd, ref MemoryMarshal.GetReference(statBuffer));
        if (status != 0)
            return false;
        var mode = MemoryMarshal.Read<ushort>(statBuffer[4..]);
        return (mode & 0xF000) == 0x8000;
    }

    private static bool IsLinuxRegularFileDescriptor(int fd, int modeOffset)
    {
        Span<byte> statBuffer = stackalloc byte[256];
        if (UnixFstat(fd, ref MemoryMarshal.GetReference(statBuffer)) != 0)
            return false;
        var mode = MemoryMarshal.Read<uint>(statBuffer[modeOffset..]);
        return (mode & 0xF000) == 0x8000;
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
}
