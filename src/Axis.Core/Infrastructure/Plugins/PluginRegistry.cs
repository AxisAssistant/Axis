using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>In-memory registry for explicitly supplied plugin manifests.</summary>
public sealed class PluginRegistry : IPluginRegistry
{
    private readonly Dictionary<string, PluginManifest> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IReadOnlyList<PluginManifest> ListInstalled()
    {
        _gate.Wait();
        try { return _plugins.Values.ToArray(); }
        finally { _gate.Release(); }
    }

    public bool TryGet(string pluginId, out PluginManifest? manifest)
    {
        _gate.Wait();
        try { return _plugins.TryGetValue(pluginId, out manifest); }
        finally { _gate.Release(); }
    }

    public async Task RegisterAsync(PluginManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        PluginManifestValidator.Validate(manifest);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_plugins.TryAdd(manifest.Id, manifest))
                throw new InvalidOperationException($"Plugin '{manifest.Id}' is already registered.");
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> UnregisterAsync(string pluginId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return _plugins.Remove(pluginId); }
        finally { _gate.Release(); }
    }
}

internal static class PluginManifestValidator
{
    public static void Validate(PluginManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Name);
        if (manifest.Name.Length > 512)
            throw new ArgumentException("Plugin names must not exceed 512 characters.", nameof(manifest));
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Version);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Description);
        if (manifest.Description.Length > 2048)
            throw new ArgumentException("Plugin descriptions must not exceed 2048 characters.", nameof(manifest));
        ArgumentNullException.ThrowIfNull(manifest.Launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Launch.Command);
        if (manifest.Launch.Arguments is null || manifest.Launch.Arguments.Any(argument => argument is null))
            throw new ArgumentException("Plugin launch arguments must be a non-null list of non-null strings.", nameof(manifest));
        if (manifest.Launch.Transport != PluginTransportKind.Stdio)
            throw new NotSupportedException("Only stdio plugin transport is currently supported.");
        if (manifest.RequiredPermissions is null || manifest.RequiredPermissions.Any(p => p is null || string.IsNullOrWhiteSpace(p.Scope)))
            throw new ArgumentException("Plugin permissions must have non-empty scopes.", nameof(manifest));
        var classifications = manifest.ToolClassifications ?? Array.Empty<PluginToolClassification>();
        if (classifications.Any(item => item is null || string.IsNullOrWhiteSpace(item.Name)))
            throw new ArgumentException("Plugin tool classifications must have non-empty tool names.", nameof(manifest));
        if (classifications.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != classifications.Count)
            throw new ArgumentException("Plugin tool classifications must be unique.", nameof(manifest));
        if (manifest.RequiredPermissions.Select(permission => permission.Scope).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.RequiredPermissions.Count)
            throw new ArgumentException("Plugin permission scopes must be unique per manifest.", nameof(manifest));
        foreach (var classification in classifications)
        {
            if (PluginPermissionEvaluator.IsProhibitedRisk(classification.Risk))
                throw new ArgumentException($"Plugin tool '{classification.Name}' uses a prohibited risk classification.", nameof(manifest));
            // An explicit classification is a local policy override. If a scope is
            // declared for the same tool it must agree, but tools and schemas are
            // discovered dynamically from the MCP server and need not be repeated
            // in the manifest.
            var permission = manifest.RequiredPermissions.FirstOrDefault(item =>
                string.Equals(item.Scope, classification.Name, StringComparison.OrdinalIgnoreCase));
            if (permission is not null && permission.Risk != classification.Risk)
                throw new ArgumentException($"Plugin tool '{classification.Name}' classification does not match its permission risk.", nameof(manifest));
        }
    }
}
