using System.Text.Json;

namespace Axis.Core.Contracts.Plugins;

public enum PluginState
{
    Stopped,
    Starting,
    Running,
    Faulted
}

public sealed record PluginInvocationRequest(string PluginId, string ToolName, JsonElement Arguments);

/// <summary>Represents a running out-of-process plugin instance. Tool calls must still pass through ExecutionGateway.</summary>
public interface IPluginSession : IAsyncDisposable
{
    PluginManifest Manifest { get; }
    PluginState State { get; }
    IReadOnlyList<ToolDefinition> Tools { get; }
    IReadOnlyList<Axis.Core.Infrastructure.Plugins.PluginTool> GetDiscoveredTools();
    Task<ToolResult> InvokeToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>Manages the lifecycle of out-of-process plugins and enforces their declared permissions at runtime.</summary>
public interface IPluginHost
{
    Task<IPluginSession> StartAsync(
        PluginManifest manifest,
        IReadOnlyCollection<PluginPermissionGrant> grantedPermissions,
        CancellationToken cancellationToken);

    Task StopAsync(string pluginId, CancellationToken cancellationToken);
    IReadOnlyList<IPluginSession> GetRunningSessions();
}

/// <summary>Tracks installed out-of-process plugin manifests.</summary>
public interface IPluginRegistry
{
    IReadOnlyList<PluginManifest> ListInstalled();
    bool TryGet(string pluginId, out PluginManifest? manifest);
    Task RegisterAsync(PluginManifest manifest, CancellationToken cancellationToken);
    Task<bool> UnregisterAsync(string pluginId, CancellationToken cancellationToken);
}

/// <summary>Stores user-approved plugin permission grants independently from plugin manifests.</summary>
public interface IPluginGrantStore
{
    IReadOnlyList<PluginPermissionGrant> GetGrants(string pluginId);
    Task SaveInstallationAsync(
        PluginManifest manifest,
        IReadOnlyCollection<PluginPermissionGrant> grants,
        CancellationToken cancellationToken);
}
