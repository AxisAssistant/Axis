using Axis.Core.Contracts.Platform;
using Axis.Core.Infrastructure.Platform;

namespace Axis.Cli;

/// <summary>Detects the current OS at startup and resolves the corresponding platform adapter.</summary>
internal static class PlatformRegistration
{
    public static IPlatformAdapter CreateForCurrentOs()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return new Axis.Platform.Windows.WindowsPlatformAdapter();
#endif
        if (OperatingSystem.IsMacOS())
            return new NullPlatformAdapter("macOS", "macOS platform adapter is planned after Windows.");
        if (OperatingSystem.IsLinux())
            return new NullPlatformAdapter("Linux", "Linux platform adapter is deferred.");
        return new NullPlatformAdapter(Environment.OSVersion.Platform.ToString());
    }

    /// <summary>Returns the file-system behaviour for the current OS (data directory permissions, path comparison, regular-file checks).</summary>
    public static IPlatformFileSystem CreateFileSystemForCurrentOs()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return new Axis.Platform.Windows.WindowsFileSystem();
#endif
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This build of Axis does not include the Windows platform project.");
        return new Axis.Platform.Unix.UnixFileSystem();
    }
}
