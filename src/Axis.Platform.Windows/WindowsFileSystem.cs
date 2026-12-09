using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;
using Microsoft.Win32.SafeHandles;

namespace Axis.Platform.Windows;

/// <summary>Windows file-system behaviour for Axis.</summary>
public sealed class WindowsFileSystem : IPlatformFileSystem
{
    private const uint Synchronize = 0x00100000;
    private const uint FileReadAttributes = 0x00000080;
    // Directories are only used as the starting point of the next relative open and to read their attributes. They
    // are not opened with FILE_TRAVERSE or FILE_LIST_DIRECTORY, so, as with an absolute-path open, a directory the
    // user may pass through but not list or "execute" still works.
    private const uint DirectoryAccess = FileReadAttributes | Synchronize;
    private const uint FileGenericRead = 0x00120089;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareAll = 0x00000007; // read, write and delete
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    // NtCreateFile
    private const uint FileOpen = 1;
    private const uint FileDirectoryFile = 0x00000001;
    private const uint FileSequentialOnly = 0x00000004;
    private const uint FileSynchronousIoNonAlert = 0x00000020;
    private const uint FileNonDirectoryFile = 0x00000040;
    private const uint FileOpenReparsePointOption = 0x00200000;
    private const uint ObjCaseInsensitive = 0x00000040;

    private const uint FileTypeDisk = 1;

    public StringComparison PathComparison => StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Creates the directory, which inherits the ACL of its parent. The default data directory lives under
    /// %LOCALAPPDATA%, which Windows already restricts to the user, SYSTEM and administrators.
    /// </summary>
    public void EnsurePrivateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(path);
    }

    /// <summary>
    /// Opens the root without following a reparse point at the root itself, then each component beneath it with
    /// NtCreateFile relative to the previous directory handle and FILE_OPEN_REPARSE_POINT. A component that is (or is
    /// swapped for) a symbolic link, junction or other reparse point is opened as itself, seen on its handle, and
    /// refused, so the walk never leaves the root. FILE_FLAG_OPEN_REPARSE_POINT on a full path would protect only the
    /// final component. Reparse points in the root's own ancestors are followed: the root is the configured trust
    /// boundary. The file handle is opened for overlapped I/O so a read in progress can be cancelled.
    /// </summary>
    public RegularFileOpenResult OpenRegularFileForRead(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(relativePath);
        if (SplitComponents(relativePath) is not { Length: > 0 } components)
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.Failed);

        string extendedRoot;
        try
        {
            // Trim a trailing separator so the root's own name, not "name\", is what is opened without following.
            extendedRoot = ToExtendedPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.Failed);
        }

        SafeFileHandle? directory = CreateFile(
            extendedRoot, DirectoryAccess, FileShareAll, 0, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, 0);
        if (directory.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            directory.Dispose();
            return RegularFileOpenResult.Rejected(MapWin32Error(error));
        }

        SafeFileHandle? file = null;
        try
        {
            if (CheckDirectory(directory) is { } rootRejection)
                return RegularFileOpenResult.Rejected(rootRejection);

            for (var index = 0; index < components.Length - 1; index++)
            {
                var status = OpenRelative(
                    directory, components[index], DirectoryAccess, FileShareAll,
                    FileDirectoryFile | FileOpenReparsePointOption | FileSynchronousIoNonAlert, out var child);
                if (status < 0)
                {
                    child.Dispose();
                    return RegularFileOpenResult.Rejected(MapNtStatus(status));
                }
                directory.Dispose();
                directory = child;
                if (CheckDirectory(directory) is { } rejection)
                    return RegularFileOpenResult.Rejected(rejection);
            }

            var fileStatus = OpenRelative(
                directory, components[^1], FileGenericRead, FileShareRead,
                // No FILE_SYNCHRONOUS_IO_* option: the handle is overlapped, matching isAsync below.
                FileNonDirectoryFile | FileOpenReparsePointOption | FileSequentialOnly,
                out var opened);
            if (fileStatus < 0)
            {
                opened.Dispose();
                return RegularFileOpenResult.Rejected(MapNtStatus(fileStatus));
            }
            file = opened;

            // Verify on the opened handle itself. The reparse point was not followed, so a link shows up here.
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.LinkDenied);
            if (GetFileType(file) != FileTypeDisk ||
                (attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);
            }

            var stream = new FileStream(file, FileAccess.Read, 16 * 1024, isAsync: true);
            file = null;
            return RegularFileOpenResult.Opened(stream);
        }
        catch (UnauthorizedAccessException)
        {
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.AccessDenied);
        }
        catch (IOException)
        {
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.Failed);
        }
        finally
        {
            file?.Dispose();
            directory.Dispose();
        }
    }

    /// <summary>Null when the handle is a real directory; otherwise why the walk stops there.</summary>
    private static RegularFileOpenStatus? CheckDirectory(SafeFileHandle handle)
    {
        var attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return RegularFileOpenStatus.LinkDenied;
        if ((attributes & FileAttributes.Directory) == 0)
            return RegularFileOpenStatus.NotFound;
        return null;
    }

    /// <summary>Splits a relative path into names, or null when it is rooted or has an empty, "." or ".." component.</summary>
    private static string[]? SplitComponents(string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
            return null;
        var components = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        return components.Any(component =>
            component is "" or "." or ".." || component.Contains('\0') || component.Length > short.MaxValue / sizeof(char))
            ? null
            : components;
    }

    private static unsafe int OpenRelative(
        SafeFileHandle directory, string name, uint access, uint share, uint options, out SafeFileHandle handle)
    {
        fixed (char* buffer = name)
        {
            var byteLength = (ushort)(name.Length * sizeof(char));
            var objectName = new UnicodeString { Length = byteLength, MaximumLength = byteLength, Buffer = (nint)buffer };
            var objectAttributes = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes),
                RootDirectory = directory.DangerousGetHandle(),
                ObjectName = (nint)(&objectName),
                // Win32 opens are case-insensitive; NtCreateFile is only when asked.
                Attributes = ObjCaseInsensitive
            };
            var status = NtCreateFile(
                out handle, access, ref objectAttributes, out _, 0, 0, share, FileOpen, options, 0, 0);
            GC.KeepAlive(directory);
            return status;
        }
    }

    private static RegularFileOpenStatus MapWin32Error(int error) => error switch
    {
        2 or 3 or 267 => RegularFileOpenStatus.NotFound, // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_DIRECTORY
        5 => RegularFileOpenStatus.AccessDenied,          // ERROR_ACCESS_DENIED
        _ => RegularFileOpenStatus.Failed
    };

    private static RegularFileOpenStatus MapNtStatus(int status) => unchecked((uint)status) switch
    {
        0xC0000034 or 0xC000003A or 0xC0000033 or 0xC0000103 => RegularFileOpenStatus.NotFound, // name/path not found, name invalid, not a directory
        0xC0000022 => RegularFileOpenStatus.AccessDenied,
        0xC00000BA => RegularFileOpenStatus.NotRegularFile, // STATUS_FILE_IS_A_DIRECTORY
        _ => RegularFileOpenStatus.Failed
    };

    /// <summary>
    /// Full path with the \\?\ prefix, as .NET adds internally, so paths longer than MAX_PATH also open through
    /// CreateFileW. The path is normalized by Path.GetFullPath first because the prefix turns off normalization.
    /// </summary>
    private static string ToExtendedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out SafeFileHandle fileHandle, uint desiredAccess, ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock, nint allocationSize, uint fileAttributes, uint shareAccess,
        uint createDisposition, uint createOptions, nint eaBuffer, uint eaLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);
}
