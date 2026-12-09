using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;
using Microsoft.Win32.SafeHandles;

namespace Axis.Platform.Windows;

/// <summary>Windows file-system behaviour for Axis.</summary>
public sealed class WindowsFileSystem : IPlatformFileSystem
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileTypeDisk = 1;

    /// <summary>
    /// CreateFileW flags for reading. FILE_FLAG_OPEN_REPARSE_POINT makes Windows open a final symbolic link or other
    /// reparse point itself instead of following it, so the check on the opened handle sees the link, not its target.
    /// File.OpenHandle cannot pass this flag, which is why the file is opened with CreateFileW.
    /// </summary>
    private const uint ReadFlags = FileFlagOpenReparsePoint | FileFlagOverlapped | FileFlagSequentialScan;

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

    public RegularFileOpenResult OpenRegularFileForRead(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Directory.Exists(path))
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);

        string extendedPath;
        try
        {
            extendedPath = ToExtendedPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.Failed);
        }

        SafeFileHandle? handle = CreateFile(extendedPath, GenericRead, FileShareRead, 0, OpenExisting, ReadFlags, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return RegularFileOpenResult.Rejected(error switch
            {
                2 or 3 => RegularFileOpenStatus.NotFound,      // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
                5 => RegularFileOpenStatus.AccessDenied,        // ERROR_ACCESS_DENIED (also a directory swapped in)
                _ => RegularFileOpenStatus.Failed
            });
        }

        try
        {
            // Verify on the opened handle itself. Because the reparse point was not followed, a link swapped in
            // after the tool's path check shows up here as a reparse point and is refused.
            var attributes = File.GetAttributes(handle);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.LinkDenied);
            if (GetFileType(handle) != FileTypeDisk ||
                (attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);
            }

            var stream = new FileStream(handle, FileAccess.Read, 16 * 1024, isAsync: true);
            handle = null;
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
            handle?.Dispose();
        }
    }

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

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);
}
