using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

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
        if (_active.ContainsKey(pluginId)) return ToolResult.Success($"Plugin '{pluginId}' is already running.");
        if (!registry.TryGet(pluginId, out var manifest) || manifest is null)
            return ToolResult.Failure("plugin_not_installed", $"Plugin '{pluginId}' is not installed.");
        IPluginSession? session = null;
        try
        {
            session = await host.StartAsync(manifest, grantStore.GetGrants(pluginId), cancellationToken).ConfigureAwait(false);
            foreach (var tool in session.Tools)
                if (executionRegistry.TryGet(tool.Name, out _))
                    throw new InvalidOperationException($"Tool '{tool.Name}' is already registered.");
            var wrappers = session.GetDiscoveredTools();
            foreach (var wrapper in wrappers) executionRegistry.Register(wrapper);
            foreach (var wrapper in wrappers) modelTools.Add(wrapper);
            _active.Add(pluginId, wrappers);
            return ToolResult.Success($"Plugin '{pluginId}' started; its tools are available to the local model.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException or ArgumentException or IOException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            if (session is not null) await host.StopAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
            return ToolResult.Failure("plugin_start_failed", exception.Message);
        }
    }

    public async Task<ToolResult> StopAsync(string pluginId, CancellationToken cancellationToken)
    {
        if (!_active.Remove(pluginId, out var wrappers))
            return ToolResult.Failure("plugin_not_running", $"Plugin '{pluginId}' is not running.");
        await host.StopAsync(pluginId, cancellationToken).ConfigureAwait(false);
        foreach (var wrapper in wrappers)
        {
            executionRegistry.Unregister(wrapper.Definition.Name);
            modelTools.Remove(wrapper);
        }
        return ToolResult.Success($"Plugin '{pluginId}' stopped.");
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
            var attributes = File.GetAttributes(path);
            var info = new FileInfo(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || !info.Exists || info.Length > 1024 * 1024)
                return ToolResult.Failure("invalid_manifest_file", "Manifest must be a regular file no larger than 1 MB.");
            var manifestBytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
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
            if (!permitNewGrants && !allowAutonomousCoveredInstall && decision.UncoveredPermissions.Count == 0)
                return ToolResult.Failure("plugin_sandbox_required", "No-new-permission installation is deferred until the plugin OS sandbox is available.");
            await catalog.SaveInstallationAsync(manifest, existing, cancellationToken).ConfigureAwait(false);
            return ToolResult.Success($"Installed plugin '{manifest.Name}' ({manifest.Id}).");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return ToolResult.Failure("plugin_install_failed", exception.Message);
        }
    }
}

public sealed class PluginUninstallTool(PluginCatalogStore catalog, PluginRuntimeManager runtime) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "plugin_uninstall", "Remove an installed plugin and its saved permissions.",
        new(new Dictionary<string, ToolValueType> { ["plugin_id"] = ToolValueType.String }, new HashSet<string> { "plugin_id" }),
        ToolRisk.ReversibleWrite);

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var pluginId = arguments.GetProperty("plugin_id").GetString()!;
        if (!catalog.TryGet(pluginId, out _)) return ToolResult.Failure("plugin_not_installed", $"Plugin '{pluginId}' is not installed.");
        if (runtime is not null) await runtime.StopAsync(pluginId, cancellationToken).ConfigureAwait(false);
        var removed = await catalog.UnregisterAsync(pluginId, cancellationToken).ConfigureAwait(false);
        return removed ? ToolResult.Success($"Uninstalled plugin '{pluginId}' and removed its saved grants.") :
            ToolResult.Failure("plugin_uninstall_failed", $"Plugin '{pluginId}' could not be removed.");
    }
}
