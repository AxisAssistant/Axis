using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

/// <summary>Windows platform adapter scaffold. Capabilities report NotImplemented until Win32 backends are implemented.</summary>
public sealed class WindowsPlatformAdapter : IPlatformAdapter, IPluginProcessLauncherProvider
{
    public string PlatformName => "Windows";
    public IInputController Input { get; } = new WindowsInputController();
    public IScreenCapture ScreenCapture { get; } = new WindowsScreenCapture();
    public IUiAutomation UiAutomation { get; } = new WindowsUiAutomation();
    public ICredentialStore Credentials { get; } = new WindowsCredentialStore();
    public IAutostart Autostart { get; } = new WindowsAutostart();
    public IFocusMonitor FocusMonitor { get; } = new WindowsFocusMonitor();
    public IPluginProcessLauncher PluginProcessLauncher { get; } = new WindowsPluginProcessLauncher();

    private static PlatformCapabilityAvailability PendingAvailability(string capability) =>
        OperatingSystem.IsWindows()
            ? PlatformCapabilityAvailability.NotImplemented($"Windows '{capability}' backend is not implemented yet.")
            : PlatformCapabilityAvailability.Unavailable($"Windows '{capability}' backend is only available on Windows.");

    private sealed class WindowsInputController : IInputController
    {
        public string CapabilityName => "input_controller";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task MovePointerAsync(int x, int y, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task TypeTextAsync(string text, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }

    private sealed class WindowsScreenCapture : IScreenCapture
    {
        public string CapabilityName => "screen_capture";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task<ScreenCaptureResult> CaptureScreenAsync(ScreenRegion? region, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }

    private sealed class WindowsUiAutomation : IUiAutomation
    {
        public string CapabilityName => "ui_automation";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task<IReadOnlyList<UiElementInfo>> GetFocusedWindowElementsAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task<bool> InvokeElementAsync(string elementId, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }

    private sealed class WindowsCredentialStore : ICredentialStore
    {
        public string CapabilityName => "credential_store";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task<bool> DeleteSecretAsync(string key, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }

    private sealed class WindowsAutostart : IAutostart
    {
        public string CapabilityName => "autostart";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }

    private sealed class WindowsFocusMonitor : IFocusMonitor
    {
        public string CapabilityName => "focus_monitor";
        public PlatformCapabilityAvailability GetAvailability() => PendingAvailability(CapabilityName);
        public Task<FocusedWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(GetAvailability().Reason);
    }
}
