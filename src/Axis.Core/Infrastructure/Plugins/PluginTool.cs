using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Gateway registered wrapper for one plugin tool.</summary>
public sealed class PluginTool : ITool
{
    private readonly IPluginSession _session;
    private readonly PluginPermission[] _permissions;

    public PluginTool(IPluginSession session, ToolDefinition definition)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _permissions = session.Manifest.RequiredPermissions
            .Where(permission => string.Equals(permission.Scope, definition.Name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (_permissions.Length == 0)
            throw new ArgumentException($"Tool '{definition.Name}' has no matching declared permission scope.", nameof(definition));
        if (_permissions.Any(permission => permission.Risk != definition.Risk))
            throw new ArgumentException($"Tool '{definition.Name}' risk does not match its declared permissions.", nameof(definition));
    }

    public ToolDefinition Definition { get; }
    public string PluginId => _session.Manifest.Id;

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (_session.State != PluginState.Running)
            return Task.FromResult(ToolResult.Failure("plugin_not_running", "The plugin process is not running."));
        if (_permissions.Any(permission => !MatchesTarget(permission, Definition, arguments)))
            return Task.FromResult(ToolResult.Failure("plugin_permission_denied", "The call is outside the plugin's declared permission scope."));
        return _session.InvokeToolAsync(Definition.Name, arguments, cancellationToken);
    }

    private static bool MatchesTarget(PluginPermission permission, ToolDefinition definition, JsonElement arguments)
    {
        if (permission.Target is null) return true;
        if (definition.ExternalDataArguments is null) return false;
        return definition.ExternalDataArguments.Any(name =>
            arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            string.Equals(value.GetString(), permission.Target, StringComparison.OrdinalIgnoreCase));
    }
}
