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
}
