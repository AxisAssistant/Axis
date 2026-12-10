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
    IReadOnlyList<ITool> Tools { get; }
    Task<ToolResult> InvokeToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>Manages the lifecycle of out-of-process plugins and enforces their declared permissions at runtime.</summary>
public interface IPluginHost
{
    Task<IPluginSession> StartAsync(
        PluginManifest manifest,
        IReadOnlyCollection<PluginResourceGrant> resourceGrants,
        CancellationToken cancellationToken);

    /// <summary>Stops the plugin and returns the host's own status line (for example, the server's exit code).</summary>
    Task<string> StopAsync(string pluginId, CancellationToken cancellationToken);
    IReadOnlyList<IPluginSession> GetRunningSessions();
}

/// <summary>Tracks installed out-of-process plugin manifests.</summary>
public interface IPluginRegistry
{
    IReadOnlyList<PluginManifest> ListInstalled();
    bool TryGet(string pluginId, out PluginManifest? manifest, out IReadOnlyList<PluginResourceGrant>? resourceGrants);
    Task RegisterAsync(
        PluginManifest manifest,
        IReadOnlyCollection<PluginResourceGrant> resourceGrants,
        CancellationToken cancellationToken);
    Task<bool> UnregisterAsync(string pluginId, CancellationToken cancellationToken);
}
