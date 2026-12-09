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
    /// Opens with O_NOFOLLOW (a final symbolic link fails with ELOOP) and O_NONBLOCK (a named pipe does not block),
    /// then checks with fstat on the opened descriptor that it is a regular file. The flag values and the stat
    /// layout differ between macOS and Linux, so they are chosen here, in the platform project.
    /// </summary>
    public RegularFileOpenResult OpenRegularFileForRead(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsMacOS())
        {
            // macOS (Darwin): O_RDONLY=0, O_NONBLOCK=0x4, O_NOFOLLOW=0x100
            const int flags = 0x0004 | 0x0100;
            const int eloop = 62;
            return Open(path, flags, eloop, IsMacOsRegularFileDescriptor);
        }
        if (OperatingSystem.IsLinux())
        {
            var architecture = RuntimeInformation.ProcessArchitecture;
            if (LinuxReadFlags(architecture) is { } flags && LinuxStatModeOffset(architecture) is { } modeOffset)
            {
                const int eloop = 40;
                return Open(path, flags, eloop, fd => IsLinuxRegularFileDescriptor(fd, modeOffset));
            }
        }

        // No verified flag values and stat layout for this OS or architecture: refuse rather than read without the checks.
        return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);
    }

    /// <summary>
    /// open(2) flags for Linux: O_RDONLY (0) | O_NONBLOCK (0x800) | O_NOFOLLOW. O_NOFOLLOW is 0x20000 on x64
    /// (include/uapi/asm-generic/fcntl.h) but 0x8000 on Arm64 (arch/arm64/include/uapi/asm/fcntl.h), where 0x20000
    /// is O_LARGEFILE and 0x10000 is O_DIRECT. Other architectures return null and are refused.
    /// </summary>
    internal static int? LinuxReadFlags(Architecture architecture) => architecture switch
    {
        Architecture.X64 => 0x0800 | 0x20000,
        Architecture.Arm64 => 0x0800 | 0x8000,
        _ => null
    };

    /// <summary>Byte offset of st_mode (uint32) in Linux struct stat; null for architectures not verified.</summary>
    internal static int? LinuxStatModeOffset(Architecture architecture) => architecture switch
    {
        Architecture.X64 => 24,
        Architecture.Arm64 => 16,
        _ => null
    };

    private static RegularFileOpenResult Open(string path, int openFlags, int eloopErrno, Func<int, bool> isRegularFileDescriptor)
    {
        var fd = UnixOpen(path, openFlags);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            return RegularFileOpenResult.Rejected(errno switch
            {
                2 => RegularFileOpenStatus.NotFound,
                1 or 13 => RegularFileOpenStatus.AccessDenied,
                21 => RegularFileOpenStatus.NotRegularFile,
                _ when errno == eloopErrno => RegularFileOpenStatus.LinkDenied,
                _ => RegularFileOpenStatus.Failed
            });
        }

        SafeFileHandle? handle = null;
        try
        {
            handle = new SafeFileHandle((nint)fd, ownsHandle: true);
            if (!isRegularFileDescriptor(fd))
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);

            var stream = new FileStream(handle, FileAccess.Read, 16 * 1024, isAsync: false);
            handle = null;
            return RegularFileOpenResult.Opened(stream);
        }
        finally
        {
            handle?.Dispose();
        }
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

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int UnixFstat(int fd, ref byte statBuffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacOsFstatInode64(int fd, ref byte statBuffer);
}
