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
    private const ushort GroupOrOtherWrite = 0x0012; // S_IWGRP | S_IWOTH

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
    /// with an absolute-path open, they need search permission but not read permission.
    /// <para>
    /// Before opening the final entry, fstatat(AT_SYMLINK_NOFOLLOW) rejects symbolic links and anything that is not a
    /// regular file (devices, named pipes, sockets, directories), so open(2) is not called on them: opening one can
    /// have side effects, such as releasing a writer waiting on a named pipe. The check and the open are two lookups
    /// of the same name, and neither macOS nor this shared code has a supported way to open exactly the object that
    /// was checked. So the file is only opened when no other user can replace the entry between the two: the
    /// directory that holds it must be owned by the current user or root, must not be writable by its group or by
    /// others, and on macOS must have no access-control entry that lets anyone else add files to it or change its
    /// permissions or owner. Otherwise the open is
    /// refused with <see cref="RegularFileOpenStatus.DirectoryWritableByOthers"/>. The directory is the one already
    /// opened by the walk, so it cannot itself be swapped, and only its owner or root can change its permissions. A
    /// process of the same user can still replace the entry, but it can open the replacement itself with the same
    /// rights, so Axis opening it gives it nothing more.
    /// </para>
    /// <para>
    /// The open itself uses O_NONBLOCK | O_NOFOLLOW | O_NOCTTY | O_CLOEXEC (a named pipe does not block, a link is not
    /// followed, a terminal does not become the controlling terminal), and fstat on the opened descriptor rejects
    /// anything that is not a regular file. Links in the root's own ancestors are followed: the root is the
    /// configured trust boundary.
    /// </para>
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
            if (CheckOnlyOwnerCanChangeEntries(directory, flags) is { } replaceable)
                return RegularFileOpenResult.Rejected(replaceable);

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
    /// open(2)/fstatat(2) flag values, ELOOP and the byte offsets of st_mode and st_uid in struct stat for one OS and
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
        int StatModeOffset,
        int StatOwnerOffset);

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
    // st_mode is at byte offset 4 and st_uid at 16 of the 144-byte struct stat on both Arm64 and x64.
    internal static readonly OpenFlags MacOsOpenFlags = new(
        NonBlock: 0x0004,
        NoFollow: 0x0100,
        NoCtty: 0x20000,
        Directory: 0x100000,
        SearchOnly: 0x40000000,
        CloseOnExec: 0x1000000,
        AtSymlinkNoFollow: 0x0020,
        Eloop: 62,
        StatModeOffset: 4,
        StatOwnerOffset: 16);

    /// <summary>
    /// Linux flag values. O_NONBLOCK (0x800), O_NOCTTY (0x100), O_PATH (0x200000), O_CLOEXEC (0x80000) and
    /// AT_SYMLINK_NOFOLLOW (0x100, include/uapi/linux/fcntl.h) are shared, but O_NOFOLLOW and O_DIRECTORY are
    /// 0x20000 and 0x10000 on x64 (include/uapi/asm-generic/fcntl.h) and 0x8000 and 0x4000 on Arm64
    /// (arch/arm64/include/uapi/asm/fcntl.h), where 0x10000 is O_DIRECT and 0x20000 is O_LARGEFILE. ELOOP is 40.
    /// st_mode is at byte offset 24 of struct stat on x64 and 16 on Arm64, and st_uid at 28 and 24. Other
    /// architectures return null and are refused.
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
            StatModeOffset: 24,
            StatOwnerOffset: 28),
        Architecture.Arm64 => new(
            NonBlock: 0x0800,
            NoFollow: 0x8000,
            NoCtty: 0x0100,
            Directory: 0x4000,
            SearchOnly: 0x200000,
            CloseOnExec: 0x80000,
            AtSymlinkNoFollow: 0x0100,
            Eloop: 40,
            StatModeOffset: 16,
            StatOwnerOffset: 24),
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

    // st_mode is 16 bits on macOS and 32 on Linux; the file-type and permission bits are in the low 16, and all
    // supported architectures are little-endian. st_uid is 32 bits everywhere.
    private static ushort ReadStatMode(ReadOnlySpan<byte> statBuffer, OpenFlags flags) =>
        MemoryMarshal.Read<ushort>(statBuffer[flags.StatModeOffset..]);

    private static uint ReadStatOwner(ReadOnlySpan<byte> statBuffer, OpenFlags flags) =>
        MemoryMarshal.Read<uint>(statBuffer[flags.StatOwnerOffset..]);

    // statBuffer must be large enough for struct stat on every supported OS and architecture (144 bytes on macOS and
    // Linux x64, 128 on Linux Arm64).
    private static int Fstat(int fd, Span<byte> statBuffer) =>
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacOsFstatInode64(fd, ref MemoryMarshal.GetReference(statBuffer))
            : UnixFstat(fd, ref MemoryMarshal.GetReference(statBuffer));

    private static bool IsRegularFileDescriptor(int fd, OpenFlags flags)
    {
        Span<byte> statBuffer = stackalloc byte[256];
        if (Fstat(fd, statBuffer) != 0)
            return false;
        return (ReadStatMode(statBuffer, flags) & FileTypeMask) == RegularFileType;
    }

    /// <summary>
    /// Refuses unless only the current user or root can add an entry to <paramref name="directory"/>, which is what
    /// putting a named pipe or other object under the checked name takes (by creating, renaming or linking it).
    /// Returns null when the entry cannot be replaced by another user.
    /// </summary>
    private static RegularFileOpenStatus? CheckOnlyOwnerCanChangeEntries(SafeFileHandle directory, OpenFlags flags)
    {
        Span<byte> statBuffer = stackalloc byte[256];
        var fd = (int)directory.DangerousGetHandle();
        try
        {
            if (Fstat(fd, statBuffer) != 0)
                return RegularFileOpenStatus.Failed;
            var effectiveUserId = UnixGetEffectiveUserId();
            if (!IsWritableOnlyByOwner(ReadStatOwner(statBuffer, flags), ReadStatMode(statBuffer, flags), effectiveUserId))
                return RegularFileOpenStatus.DirectoryWritableByOthers;
            // Linux reflects POSIX ACLs that grant write in the group write bit (the ACL mask), which the check above
            // already refuses. macOS keeps ACLs apart from the mode bits, so they are read separately.
            if (OperatingSystem.IsMacOS() && MacOsAclLetsOthersChangeEntries(fd, effectiveUserId) != false)
                return RegularFileOpenStatus.DirectoryWritableByOthers;
            return null;
        }
        finally
        {
            GC.KeepAlive(directory);
        }
    }

    /// <summary>
    /// True when a directory with this owner and mode can only be changed by <paramref name="effectiveUserId"/> or
    /// root: it is owned by one of them and has no group or other write bit. A sticky, shared directory such as /tmp
    /// is refused too, to keep the rule simple.
    /// </summary>
    internal static bool IsWritableOnlyByOwner(uint owner, ushort mode, uint effectiveUserId) =>
        (owner == effectiveUserId || owner == 0) && (mode & GroupOrOtherWrite) == 0;

    /// <summary>
    /// Whether the directory's extended ACL lets someone other than the current user put a new entry in the directory:
    /// an allow entry that grants adding files (ACL_ADD_FILE), or changing the directory's permissions or owner
    /// (ACL_WRITE_SECURITY, ACL_CHANGE_OWNER), with which they could grant themselves the first. Entries for the
    /// current user are skipped, as are entries that only apply to children (ACL_ENTRY_ONLY_INHERIT); deny entries,
    /// such as the "everyone deny delete" on a home folder's Documents, do not matter. An entry for a group counts
    /// even when the current user is its only member. Returns null when the ACL cannot be read, which the caller
    /// treats as a refusal.
    /// </summary>
    private static bool? MacOsAclLetsOthersChangeEntries(int fd, uint effectiveUserId)
    {
        var acl = MacOsAclGetFd(fd, MacOsAclTypeExtended);
        if (acl == 0)
            return Marshal.GetLastPInvokeError() == ENOENT ? false : null; // ENOENT: the directory has no ACL
        try
        {
            Span<byte> currentUser = stackalloc byte[16];
            if (MacOsUserIdToUuid(effectiveUserId, ref MemoryMarshal.GetReference(currentUser)) != 0)
                return null;
            var entryId = MacOsAclFirstEntry;
            // acl_get_entry fails once there are no more entries; it reports nothing else for an ACL it was given
            // by acl_get_fd_np, so the end of the list and a failure cannot be told apart here.
            while (MacOsAclGetEntry(acl, entryId, out var entry) == 0)
            {
                entryId = MacOsAclNextEntry;
                if (MacOsAclGetTagType(entry, out var tag) != 0)
                    return null;
                if (tag != MacOsAclExtendedAllow)
                    continue;
                if (MacOsAclGetFlagset(entry, out var flagset) != 0)
                    return null;
                var onlyInherit = MacOsAclGetFlag(flagset, MacOsAclEntryOnlyInherit);
                if (onlyInherit == 1)
                    continue;
                if (onlyInherit != 0 || MacOsAclGetPermset(entry, out var permset) != 0)
                    return null;
                if (IsAclEntryFor(entry, currentUser) is not { } forCurrentUser)
                    return null;
                if (forCurrentUser)
                    continue;
                foreach (var permission in MacOsAclPermissionsThatChangeEntries)
                {
                    // 1 when granted, 0 when not, -1 on error (treated as granted).
                    if (MacOsAclGetPerm(permset, permission) != 0)
                        return true;
                }
            }
            return false;
        }
        finally
        {
            MacOsAclFree(acl);
        }
    }

    // The qualifier of an allow or deny entry is the 16-byte UUID of the user or group it applies to.
    private static bool? IsAclEntryFor(nint entry, ReadOnlySpan<byte> userUuid)
    {
        var qualifier = MacOsAclGetQualifier(entry);
        if (qualifier == 0)
            return null;
        try
        {
            var entryUuid = new byte[16];
            Marshal.Copy(qualifier, entryUuid, 0, entryUuid.Length);
            return userUuid.SequenceEqual(entryUuid);
        }
        finally
        {
            MacOsAclFree(qualifier);
        }
    }

    // macOS sys/acl.h: ACL_TYPE_EXTENDED=0x100, ACL_FIRST_ENTRY=0, ACL_NEXT_ENTRY=-1, ACL_EXTENDED_ALLOW=1,
    // ACL_ENTRY_ONLY_INHERIT=1<<8, ACL_ADD_FILE (ACL_WRITE_DATA)=1<<2, ACL_WRITE_SECURITY=1<<12, ACL_CHANGE_OWNER=1<<13.
    private const int MacOsAclTypeExtended = 0x100;
    private const int MacOsAclFirstEntry = 0;
    private const int MacOsAclNextEntry = -1;
    private const int MacOsAclExtendedAllow = 1;
    private const int MacOsAclEntryOnlyInherit = 1 << 8;
    private static readonly int[] MacOsAclPermissionsThatChangeEntries = [1 << 2, 1 << 12, 1 << 13];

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

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint UnixGetEffectiveUserId();

    [DllImport("libc", EntryPoint = "acl_get_fd_np", SetLastError = true)]
    private static extern nint MacOsAclGetFd(int fd, int type);

    [DllImport("libc", EntryPoint = "acl_get_entry")]
    private static extern int MacOsAclGetEntry(nint acl, int entryId, out nint entry);

    [DllImport("libc", EntryPoint = "acl_get_tag_type")]
    private static extern int MacOsAclGetTagType(nint entry, out int tag);

    [DllImport("libc", EntryPoint = "acl_get_flagset_np")]
    private static extern int MacOsAclGetFlagset(nint entry, out nint flagset);

    [DllImport("libc", EntryPoint = "acl_get_flag_np")]
    private static extern int MacOsAclGetFlag(nint flagset, int flag);

    [DllImport("libc", EntryPoint = "acl_get_permset")]
    private static extern int MacOsAclGetPermset(nint entry, out nint permset);

    [DllImport("libc", EntryPoint = "acl_get_perm_np")]
    private static extern int MacOsAclGetPerm(nint permset, int perm);

    [DllImport("libc", EntryPoint = "acl_get_qualifier")]
    private static extern nint MacOsAclGetQualifier(nint entry);

    [DllImport("libc", EntryPoint = "mbr_uid_to_uuid")]
    private static extern int MacOsUserIdToUuid(uint uid, ref byte uuid);

    [DllImport("libc", EntryPoint = "acl_free")]
    private static extern int MacOsAclFree(nint obj);
}
