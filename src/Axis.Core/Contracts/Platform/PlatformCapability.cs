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

/// <summary>OS-specific launcher that must create plugin processes inside an enforced sandbox.</summary>
public interface IPluginProcessLauncher : IPlatformCapability
{
    Task<IPluginProcess> StartAsync(Axis.Core.Contracts.Plugins.PluginManifest manifest, CancellationToken cancellationToken);

    /// <summary>Removes persistent per-plugin sandbox profile data when the plugin is uninstalled.</summary>
    Task RemoveProfileAsync(string pluginId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Internal MCP helper process with a private, inherited Axis broker channel.</summary>
public interface IBrokeredPluginProcess : IPluginProcess
{
    /// <summary>Host-to-helper channel used for initialization and broker responses.</summary>
    Stream BrokerInput { get; }

    /// <summary>Helper-to-host channel used for broker requests.</summary>
    Stream BrokerOutput { get; }
}

/// <summary>Launches Axis-owned MCP tools with only a private broker capability in addition to stdio.</summary>
public interface IBrokeredPluginProcessLauncher : IPluginProcessLauncher
{
    Task<IBrokeredPluginProcess> StartBuiltinMcpServerAsync(string pluginId, string serverAssemblyPath, CancellationToken cancellationToken);
}

/// <summary>Standard streams and lifecycle for a sandboxed plugin process.</summary>
public interface IPluginProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    bool IsSandboxed { get; }
    bool HasExited { get; }
    void Kill();
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

public interface IPluginProcessLauncherProvider
{
    IPluginProcessLauncher PluginProcessLauncher { get; }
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
