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
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Version);
        ArgumentNullException.ThrowIfNull(manifest.Launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest.Launch.Command);
        if (manifest.Launch.Transport != PluginTransportKind.Stdio)
            throw new NotSupportedException("Only stdio plugin transport is currently supported.");
        if (manifest.RequiredPermissions is null || manifest.RequiredPermissions.Any(p => p is null || string.IsNullOrWhiteSpace(p.Scope)))
            throw new ArgumentException("Plugin permissions must have non-empty scopes.", nameof(manifest));
        if (manifest.Tools is null || manifest.Tools.Count == 0)
            throw new ArgumentException("A plugin must declare at least one tool.", nameof(manifest));
        if (manifest.Tools.Any(tool => tool is null || string.IsNullOrWhiteSpace(tool.Name)))
            throw new ArgumentException("Plugin tools must have non-empty names.", nameof(manifest));
        if (manifest.Tools.Select(tool => tool.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Tools.Count)
            throw new ArgumentException("Plugin tool names must be unique.", nameof(manifest));
    }
}
