using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Platform;
using Axis.Core.Contracts.Plugins;
using Axis.Core.Infrastructure.Files;

namespace Axis.Core.Infrastructure.Plugins;

public static class PluginManifestFile
{
    private const int MaximumBytes = 1024 * 1024;

    public static async Task<byte[]> ReadBytesAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!ReadTextFileTool.TryOpenRegularFile(path, out var stream, out var error))
            throw new IOException(error?.Content ?? "Plugin manifest must be a regular file.");

        var openedStream = stream!;
        await using (openedStream.ConfigureAwait(false))
        {
            if (!openedStream.CanSeek || openedStream.Length > MaximumBytes)
                throw new IOException("Plugin manifest must be a regular file no larger than 1 MB.");
            var buffer = new byte[MaximumBytes + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await openedStream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
            if (count > MaximumBytes)
                throw new IOException("Plugin manifest must be a regular file no larger than 1 MB.");
            return buffer.AsSpan(0, count).ToArray();
        }
    }
}

/// <summary>Starts and stops installed plugins while updating the active model tool set.</summary>
public sealed class PluginRuntimeManager(
    IPluginHost host,
    IPluginRegistry registry,
    IPluginGrantStore grantStore,
    ToolRegistry executionRegistry,
    IList<ITool> modelTools)
{
    private readonly Dictionary<string, IReadOnlyList<PluginTool>> _active = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ToolResult> StartAsync(string pluginId, CancellationToken cancellationToken)
    {
        await ReconcileExitedSessionsAsync(CancellationToken.None).ConfigureAwait(false);
        if (_active.ContainsKey(pluginId)) return ToolResult.Success($"Plugin '{pluginId}' is already running.");
        if (!registry.TryGet(pluginId, out var manifest) || manifest is null)
            return ToolResult.Failure("plugin_not_installed", $"Plugin '{pluginId}' is not installed.");
        IPluginSession? session = null;
        var registeredWrappers = new List<PluginTool>();
        try
        {
            session = await host.StartAsync(manifest, grantStore.GetGrants(pluginId), cancellationToken).ConfigureAwait(false);
            foreach (var tool in session.Tools)
                if (executionRegistry.TryGet(tool.Name, out _))
                    throw new InvalidOperationException($"Tool '{tool.Name}' is already registered.");
            var wrappers = session.GetDiscoveredTools();
            foreach (var wrapper in wrappers)
            {
                executionRegistry.Register(wrapper);
                registeredWrappers.Add(wrapper);
                modelTools.Add(wrapper);
            }
            _active.Add(pluginId, wrappers);
            return ToolResult.Success($"Plugin '{pluginId}' started; its tools are available to the local model.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RollBackRegistration(registeredWrappers);
            if (session is not null) await host.StopAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            RollBackRegistration(registeredWrappers);
            if (session is not null) await host.StopAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
            return ToolResult.Failure("plugin_start_failed", exception.Message);
        }
    }

    public async Task ReconcileExitedSessionsAsync(CancellationToken cancellationToken)
    {
        var sessions = host.GetRunningSessions().ToDictionary(session => session.Manifest.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (pluginId, wrappers) in _active.ToArray())
        {
            if (sessions.TryGetValue(pluginId, out var session) && session.State == PluginState.Running)
                continue;
            _active.Remove(pluginId);
            await StopAndRemoveAsync(pluginId, wrappers, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ToolResult> StopAsync(string pluginId, CancellationToken cancellationToken)
    {
        await ReconcileExitedSessionsAsync(CancellationToken.None).ConfigureAwait(false);
        if (!_active.Remove(pluginId, out var wrappers))
            return ToolResult.Failure("plugin_not_running", $"Plugin '{pluginId}' is not running.");
        await StopAndRemoveAsync(pluginId, wrappers, cancellationToken).ConfigureAwait(false);
        return ToolResult.Success($"Plugin '{pluginId}' stopped.");
    }

    private async Task StopAndRemoveAsync(string pluginId, IReadOnlyList<PluginTool> wrappers, CancellationToken cancellationToken)
    {
        try
        {
            await host.StopAsync(pluginId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var wrapper in wrappers)
            {
                executionRegistry.Unregister(wrapper.Definition.Name);
                modelTools.Remove(wrapper);
            }
        }
    }

    private void RollBackRegistration(IEnumerable<PluginTool> wrappers)
    {
        foreach (var wrapper in wrappers)
        {
            executionRegistry.Unregister(wrapper.Definition.Name);
            modelTools.Remove(wrapper);
        }
    }
}

public sealed class PluginStartTool(PluginRuntimeManager runtime) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "plugin_start", "Start an installed plugin for the current Axis session. Plugin tools are discovered from its MCP server and unclassified tools require confirmation on each call.",
        new(new Dictionary<string, ToolValueType> { ["plugin_id"] = ToolValueType.String }, new HashSet<string> { "plugin_id" }),
        ToolRisk.SignificantSystemChange);

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken) =>
        runtime.StartAsync(arguments.GetProperty("plugin_id").GetString()!, cancellationToken);
}

public sealed class PluginStopTool(PluginRuntimeManager runtime) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "plugin_stop", "Stop an installed plugin for the current Axis session.",
        new(new Dictionary<string, ToolValueType> { ["plugin_id"] = ToolValueType.String }, new HashSet<string> { "plugin_id" }),
        ToolRisk.RoutineCommand);

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken) =>
        runtime.StopAsync(arguments.GetProperty("plugin_id").GetString()!, cancellationToken);
}

public sealed class PluginInstallTool(
    PluginCatalogStore catalog,
    bool permitNewGrants,
    bool allowAutonomousCoveredInstall = false) : ITool
{
    public ToolDefinition Definition { get; } = new(
        permitNewGrants ? "plugin_install_with_grants" : "plugin_install",
        permitNewGrants ? "Install a plugin and save its newly approved permissions." : allowAutonomousCoveredInstall
            ? "Install a plugin using only previously approved permissions."
            : "Install a plugin using only previously approved permissions. Installation requires confirmation until OS sandboxing is available.",
        new(new Dictionary<string, ToolValueType>
        {
            ["manifest_path"] = ToolValueType.String,
            ["manifest_sha256"] = ToolValueType.String
        }, new HashSet<string> { "manifest_path", "manifest_sha256" }),
        permitNewGrants || !allowAutonomousCoveredInstall ? ToolRisk.SignificantSystemChange : ToolRisk.ReversibleWrite);

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            var path = arguments.GetProperty("manifest_path").GetString();
            if (string.IsNullOrWhiteSpace(path)) return ToolResult.Failure("invalid_manifest_path", "Manifest path is required.");
            var manifestBytes = await PluginManifestFile.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var expectedHash = arguments.GetProperty("manifest_sha256").GetString();
            var actualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifestBytes));
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                return ToolResult.Failure("manifest_changed", "The manifest changed after it was reviewed. Run the install command again.");
            var manifest = PluginManifestJson.Deserialize(System.Text.Encoding.UTF8.GetString(manifestBytes));
            var existing = catalog.GetGrants(manifest.Id);
            var decision = PluginPermissionEvaluator.EvaluateInstallation(manifest.Id, manifest.RequiredPermissions, existing);
            if (decision.IsProhibited)
                return ToolResult.Failure("plugin_permissions_prohibited", decision.Reason);
            if (decision.RequiresUserApproval && !permitNewGrants)
                return ToolResult.Failure("plugin_permission_approval_required", string.Join(Environment.NewLine,
                    decision.UncoveredPermissions.Select(permission => $"{permission.Scope}: {permission.Risk}; target={permission.Target ?? "any"}; {permission.Justification}")));
            if (decision.RequiresUserApproval && permitNewGrants)
                existing = existing.Concat(decision.UncoveredPermissions.Select(permission =>
                    new PluginPermissionGrant(permission.Scope, permission.Risk, permission.Target))).ToArray();
            await catalog.SaveInstallationAsync(manifest, existing, cancellationToken).ConfigureAwait(false);
            return ToolResult.Success($"Installed plugin '{manifest.Name}' ({manifest.Id}).");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return ToolResult.Failure("plugin_install_failed", exception.Message);
        }
    }
}

public sealed class PluginUninstallTool(PluginCatalogStore catalog, PluginRuntimeManager runtime, IPluginProcessLauncher sandboxManager) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "plugin_uninstall", "Remove an installed plugin, its saved permissions, and its OS sandbox profile data.",
        new(new Dictionary<string, ToolValueType> { ["plugin_id"] = ToolValueType.String }, new HashSet<string> { "plugin_id" }),
        ToolRisk.PermanentDeletion);

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var pluginId = arguments.GetProperty("plugin_id").GetString()!;
        if (!catalog.TryGetInstalledId(pluginId, out var installedPluginId) || installedPluginId is null)
            return ToolResult.Failure("plugin_not_installed", $"Plugin '{pluginId}' is not installed.");
        if (runtime is not null) await runtime.StopAsync(pluginId, cancellationToken).ConfigureAwait(false);
        await sandboxManager.RemoveProfileAsync(installedPluginId, cancellationToken).ConfigureAwait(false);
        var removed = await catalog.UnregisterAsync(installedPluginId, cancellationToken).ConfigureAwait(false);
        return removed ? ToolResult.Success($"Uninstalled plugin '{pluginId}' and removed its saved grants.") :
            ToolResult.Failure("plugin_uninstall_failed", $"Plugin '{pluginId}' could not be removed.");
    }
}
