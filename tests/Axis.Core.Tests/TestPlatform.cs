using Axis.Core.Contracts.Platform;

namespace Axis.Core.Tests;

/// <summary>
/// The platform implementations the tests run against, chosen the same way Axis.Cli chooses them. On Windows the
/// test project targets net10.0-windows and references Axis.Platform.Windows, so CI exercises both implementations.
/// </summary>
internal static class TestPlatform
{
    public static IPlatformFileSystem FileSystem { get; } = Create();

    private static IPlatformFileSystem Create()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return new Axis.Platform.Windows.WindowsFileSystem();
#endif
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Build the tests on Windows to include Axis.Platform.Windows.");
        return new Axis.Platform.Unix.UnixFileSystem();
    }
}
