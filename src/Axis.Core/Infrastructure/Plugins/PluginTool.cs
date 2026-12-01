using System.Text.Json;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>Gateway registered wrapper for one plugin tool.</summary>
public sealed class PluginTool : ITool
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolDefinition, string> Schemas = new();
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

    public PluginTool(IPluginSession session, ModelContextProtocol.Protocol.Tool remoteTool)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        ArgumentNullException.ThrowIfNull(remoteTool);
        var risk = GetAxisRisk(session.Manifest, remoteTool);
        var classifiedRisk = session.Manifest.ToolClassifications?.FirstOrDefault(item =>
            string.Equals(item.Name, remoteTool.Name, StringComparison.OrdinalIgnoreCase))?.Risk ?? ToolRisk.SignificantSystemChange;
        var classification = session.Manifest.ToolClassifications?.FirstOrDefault(item =>
            string.Equals(item.Name, remoteTool.Name, StringComparison.OrdinalIgnoreCase));
        var schema = PluginSchemaConverter.ToGatewaySchema(remoteTool.InputSchema);
        if (classification?.ExternalDataArguments?.Any(name => !schema.Properties.ContainsKey(name)) == true)
            throw new ArgumentException($"Tool '{remoteTool.Name}' external-data argument classification refers to an undeclared property.", nameof(remoteTool));
        Definition = new ToolDefinition(
            remoteTool.Name,
            remoteTool.Description ?? "",
            schema,
            risk,
            ExternalDataArguments: classification?.ExternalDataArguments);
        Schemas.Add(Definition, remoteTool.InputSchema.GetRawText());
        _permissions = session.Manifest.RequiredPermissions
            .Where(permission => string.Equals(permission.Scope, remoteTool.Name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // MCP owns the tool list and schema. A manifest may therefore have no
        // scope entry for a discovered tool; that tool receives the conservative
        // confirmation-required risk above. If the manifest does declare scopes,
        // however, every scoped tool must match one so target restrictions cannot
        // be silently skipped.
        if (_permissions.Length == 0 && session.Manifest.RequiredPermissions.Count > 0)
            throw new ArgumentException($"Tool '{remoteTool.Name}' has no matching locally configured permission scope.", nameof(remoteTool));
        if (_permissions.Any(permission => permission.Risk != classifiedRisk))
            throw new ArgumentException($"Tool '{remoteTool.Name}' classification does not match its configured permission.", nameof(remoteTool));
    }

    public static bool TryGetRawSchema(ToolDefinition definition, out string? schema) => Schemas.TryGetValue(definition, out schema);

    private static ToolRisk GetAxisRisk(PluginManifest manifest, ModelContextProtocol.Protocol.Tool remoteTool)
    {
        var classifications = manifest.ToolClassifications ?? Array.Empty<PluginToolClassification>();
        var classification = classifications.FirstOrDefault(item => string.Equals(item.Name, remoteTool.Name, StringComparison.OrdinalIgnoreCase));
        var risk = classification?.Risk ?? ToolRisk.SignificantSystemChange;
        var annotations = remoteTool.Annotations;
        if (annotations?.DestructiveHint != false || annotations?.OpenWorldHint != false || annotations?.ReadOnlyHint != true)
            risk = ToolRisk.SignificantSystemChange;
        return risk;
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
