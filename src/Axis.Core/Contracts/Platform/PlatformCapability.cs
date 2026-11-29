namespace Axis.Core.Contracts.Platform;

public enum PlatformCapabilityStatus
{
    Available,
    Unavailable,
    PermissionRequired,
    NotImplemented
}

public sealed record PlatformCapabilityAvailability(PlatformCapabilityStatus Status, string? Reason = null)
{
    public bool IsAvailable => Status == PlatformCapabilityStatus.Available;

    public static PlatformCapabilityAvailability Available() => new(PlatformCapabilityStatus.Available);
    public static PlatformCapabilityAvailability Unavailable(string reason) => new(PlatformCapabilityStatus.Unavailable, reason);
    public static PlatformCapabilityAvailability PermissionRequired(string reason) => new(PlatformCapabilityStatus.PermissionRequired, reason);
    public static PlatformCapabilityAvailability NotImplemented(string? reason = null) => new(PlatformCapabilityStatus.NotImplemented, reason);
}

public interface IPlatformCapability
{
    string CapabilityName { get; }
    PlatformCapabilityAvailability GetAvailability();
}

/// <summary>Aggregates OS-specific platform capabilities. Execution must still pass through ExecutionGateway.</summary>
public interface IPlatformAdapter
{
    string PlatformName { get; }
    IInputController Input { get; }
    IScreenCapture ScreenCapture { get; }
    IUiAutomation UiAutomation { get; }
    ICredentialStore Credentials { get; }
    IAutostart Autostart { get; }
    IFocusMonitor FocusMonitor { get; }

    IReadOnlyList<IPlatformCapability> GetCapabilities() =>
        [Input, ScreenCapture, UiAutomation, Credentials, Autostart, FocusMonitor];
}
