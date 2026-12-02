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
#if AXIS_MACOS
        if (OperatingSystem.IsMacOS())
            return new Axis.Platform.MacOS.MacPlatformAdapter();
#endif
        if (OperatingSystem.IsMacOS())
            return new NullPlatformAdapter("macOS", "macOS platform adapter is planned after Windows.");
        if (OperatingSystem.IsLinux())
            return new NullPlatformAdapter("Linux", "Linux platform adapter is deferred.");
        return new NullPlatformAdapter(Environment.OSVersion.Platform.ToString());
    }

    public static IPluginProcessLauncher CreatePluginProcessLauncher()
    {
        var adapter = CreateForCurrentOs();
        if (adapter is IPluginProcessLauncherProvider provider) return provider.PluginProcessLauncher;
        return new UnavailablePluginProcessLauncher(PlatformCapabilityAvailability.NotImplemented("Plugin OS sandboxing is not implemented for this platform."));
    }

    private sealed class UnavailablePluginProcessLauncher(PlatformCapabilityAvailability availability) : IPluginProcessLauncher
    {
        public string CapabilityName => "plugin_process_sandbox";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task<IPluginProcess> StartAsync(Axis.Core.Contracts.Plugins.PluginManifest manifest, CancellationToken cancellationToken) =>
            throw new PlatformNotSupportedException(availability.Reason);
    }
}
