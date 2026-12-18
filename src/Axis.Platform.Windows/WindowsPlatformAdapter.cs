using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

/// <summary>Windows platform adapter. Capabilities without an OS implementation remain unavailable.</summary>
public sealed class WindowsPlatformAdapter : IPlatformAdapter
{
    public string PlatformName => "Windows";
    public IInputController Input { get; } = new WindowsInputController();
    public IScreenCapture ScreenCapture { get; } = new WindowsScreenCapture();
    public IUiAutomation UiAutomation { get; } = new WindowsUiAutomation();
    public ICredentialStore Credentials { get; } = new WindowsCredentialStore();
    public IAutostart Autostart { get; } = new WindowsAutostart();
    public IFocusMonitor FocusMonitor { get; } = new WindowsFocusMonitor();

    private static PlatformCapabilityAvailability PendingAvailability(string capability) =>
        OperatingSystem.IsWindows()
            ? PlatformCapabilityAvailability.NotImplemented($"Windows '{capability}' backend is not implemented yet.")
            : PlatformCapabilityAvailability.Unavailable($"Windows '{capability}' backend is only available on Windows.");

    private sealed class WindowsAutostart : IAutostart
    {
        public string CapabilityName => "autostart";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }

}
