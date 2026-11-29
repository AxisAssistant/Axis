using Axis.Core.Contracts.Platform;

namespace Axis.Core.Infrastructure.Platform;

/// <summary>Fallback platform adapter for OSes whose native adapter is not yet implemented.</summary>
public sealed class NullPlatformAdapter(string platformName, string? reason = null) : IPlatformAdapter
{
    private readonly PlatformCapabilityAvailability _availability =
        PlatformCapabilityAvailability.NotImplemented(reason ?? $"Platform adapter for '{platformName}' is not implemented yet.");

    public string PlatformName { get; } = platformName;
    public IInputController Input => new NullInputController(_availability);
    public IScreenCapture ScreenCapture => new NullScreenCapture(_availability);
    public IUiAutomation UiAutomation => new NullUiAutomation(_availability);
    public ICredentialStore Credentials => new NullCredentialStore(_availability);
    public IAutostart Autostart => new NullAutostart(_availability);
    public IFocusMonitor FocusMonitor => new NullFocusMonitor(_availability);

    private sealed class NullInputController(PlatformCapabilityAvailability availability) : IInputController
    {
        public string CapabilityName => "input_controller";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task MovePointerAsync(int x, int y, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task TypeTextAsync(string text, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
    }

    private sealed class NullScreenCapture(PlatformCapabilityAvailability availability) : IScreenCapture
    {
        public string CapabilityName => "screen_capture";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task<ScreenCaptureResult> CaptureScreenAsync(ScreenRegion? region, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
    }

    private sealed class NullUiAutomation(PlatformCapabilityAvailability availability) : IUiAutomation
    {
        public string CapabilityName => "ui_automation";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task<IReadOnlyList<UiElementInfo>> GetFocusedWindowElementsAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task<bool> InvokeElementAsync(string elementId, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
    }

    private sealed class NullCredentialStore(PlatformCapabilityAvailability availability) : ICredentialStore
    {
        public string CapabilityName => "credential_store";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task<bool> DeleteSecretAsync(string key, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
    }

    private sealed class NullAutostart(PlatformCapabilityAvailability availability) : IAutostart
    {
        public string CapabilityName => "autostart";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
    }

    private sealed class NullFocusMonitor(PlatformCapabilityAvailability availability) : IFocusMonitor
    {
        public string CapabilityName => "focus_monitor";
        public PlatformCapabilityAvailability GetAvailability() => availability;
        public Task<FocusedWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken) => throw new PlatformNotSupportedException(availability.Reason);
    }
}
