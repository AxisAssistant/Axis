using System.Runtime.InteropServices;
using Axis.Core.Contracts.Platform;
using Microsoft.Win32.SafeHandles;

namespace Axis.Platform.Windows;

/// <summary>Windows file-system behaviour for Axis.</summary>
public sealed class WindowsFileSystem : IPlatformFileSystem
{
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

        SafeFileHandle? handle = null;
        try
        {
            handle = File.OpenHandle(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Verify on the opened handle itself that it is a regular disk file (not a pipe, device, directory, or reparse point).
            const uint fileTypeDisk = 1;
            var attributes = File.GetAttributes(handle);
            if (GetFileType(handle) != fileTypeDisk ||
                (attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            {
                return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotRegularFile);
            }

            var stream = new FileStream(handle, FileAccess.Read, 16 * 1024, isAsync: true);
            handle = null;
            return RegularFileOpenResult.Opened(stream);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.NotFound);
        }
        catch (UnauthorizedAccessException)
        {
            return RegularFileOpenResult.Rejected(RegularFileOpenStatus.AccessDenied);
        }
        finally
        {
            handle?.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);
}
