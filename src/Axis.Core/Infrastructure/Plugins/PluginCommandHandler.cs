using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Axis.Core.Contracts;
using Axis.Core.Contracts.Platform;
using Axis.Core.Contracts.Plugins;
using Axis.Core.Application;

namespace Axis.Core.Infrastructure.Plugins;

/// <summary>CLI-facing plugin operations. Registry changes enter through ExecutionGateway tools.</summary>
public sealed class PluginCommandHandler : ITool
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private readonly SqlitePluginRegistry _registry;
    private readonly IPluginHost _host;
    private readonly IExecutionGateway _gateway;
    private readonly IPlatformFileSystem _fileSystem;
    private readonly ConcurrentDictionary<string, PluginInstallDocument> _pending = new(StringComparer.Ordinal);

    public PluginCommandHandler(SqlitePluginRegistry registry, IPluginHost host, IExecutionGateway gateway, IPlatformFileSystem fileSystem)
    {
        _registry = registry;
        _host = host;
        _gateway = gateway;
        _fileSystem = fileSystem;
    }

    public ToolDefinition Definition { get; } = new(
        "plugin_management",
        "Manage installed MCP plugins. User supplied plugin configuration is untrusted.",
        new ToolInputSchema(
            new Dictionary<string, ToolValueType>
            {
                ["request_id"] = ToolValueType.String,
                ["action"] = ToolValueType.String,
                ["plugin_id"] = ToolValueType.String,
                ["command"] = ToolValueType.String,
                ["arguments"] = ToolValueType.Array,
                ["working_directory"] = ToolValueType.String,
                ["environment_variables"] = ToolValueType.Object,
                ["resource_grants"] = ToolValueType.Array,
                ["tool_policies"] = ToolValueType.Object
            },
            new HashSet<string>(["request_id", "action", "plugin_id"])),
        ToolRisk.SignificantSystemChange);

    public async Task<string> HandleAsync(string command, CancellationToken cancellationToken = default)
    {
        var parts = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !parts[0].Equals("/plugin", StringComparison.OrdinalIgnoreCase))
            return "Usage: /plugin list | install <manifest.json> | start <id> | stop <id> | remove <id>";
        if (parts[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var installed = _registry.ListInstalled();
            return installed.Count == 0
                ? "No plugins are installed."
                : string.Join(Environment.NewLine, installed.Select(item => $"{item.Id} — {item.Name} {item.Version}"));
        }

        if (parts.Length < 3)
            return "A plugin ID or manifest path is required.";
        var action = parts[1].ToLowerInvariant();
        var target = parts.Length > 2 ? parts[2].Trim() : string.Empty;
        if (target.Length >= 2 && target[0] == '"' && target[^1] == '"')
            target = target[1..^1];
        else if (target.Contains('"'))
            return "Plugin path or ID has unmatched quotes.";
        PluginInstallDocument? installDocument = null;
        string pluginId;
        if (action == "install")
        {
            if (target.Length == 0)
                return "A plugin manifest path is required.";
            try
            {
                installDocument = await ReadInstallDocumentAsync(target, cancellationToken).ConfigureAwait(false);
                pluginId = installDocument.Manifest.Id;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                return $"Plugin manifest was rejected: {exception.Message}";
            }
        }
        else if (action == "stop")
        {
            // Stop goes to the host, which owns the live session. It must not depend on the registry:
            // a missing or unreadable installation record must never keep a running plugin from being stopped.
            var running = _host.GetRunningSessions()
                .FirstOrDefault(session => session.Manifest.Id.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (running is null)
                return $"Plugin '{TaskNotificationFormatter.SanitizeSingleLine(target, "unknown plugin")}' is not running.";
            try { return await _host.StopAsync(running.Manifest.Id, cancellationToken).ConfigureAwait(false); }
            catch (InvalidOperationException exception) { return exception.Message; }
        }
        else
        {
            pluginId = target;
            if (!_registry.TryGet(pluginId, out _, out _))
                return $"Plugin '{pluginId}' is not installed.";
            if (action == "start")
            {
                if (!_registry.TryGet(pluginId, out var manifest, out var grants) || manifest is null || grants is null)
                    return $"Plugin '{pluginId}' is not installed.";
                try { await _host.StartAsync(manifest, grants, cancellationToken).ConfigureAwait(false); return $"Started plugin '{pluginId}'."; }
                catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or IOException)
                {
                    var detail = TaskNotificationFormatter.TruncateForDisplay(
                        TaskNotificationFormatter.SanitizeSingleLine(exception.Message, "unknown error"), 1024);
                    var safeId = TaskNotificationFormatter.SanitizeSingleLine(pluginId, "unknown plugin");
                    return $"Could not start plugin '{safeId}'. Axis reported this untrusted detail: {detail}";
                }
            }
            if (action is not "remove")
                return "Usage: /plugin list | install <manifest.json> | start <id> | stop <id> | remove <id>";
        }

        var requestId = Guid.NewGuid().ToString("N");
        if (installDocument is not null && !_pending.TryAdd(requestId, installDocument))
            return "Could not register the pending plugin installation.";
        try
        {
            var confirmation = new Dictionary<string, object?>
            {
                ["request_id"] = requestId,
                ["action"] = action,
                ["plugin_id"] = pluginId
            };
            if (installDocument is not null)
            {
                if (installDocument.Manifest.Launch.WorkingDirectory is { } workingDirectory)
                    confirmation["working_directory"] = workingDirectory;
                confirmation["command"] = installDocument.Manifest.Launch.Command;
                confirmation["arguments"] = installDocument.Manifest.Launch.Arguments;
                confirmation["environment_variables"] = installDocument.Manifest.Launch.EnvironmentVariables ?? new Dictionary<string, string>();
                confirmation["resource_grants"] = installDocument.ResourceGrants;
                confirmation["tool_policies"] = installDocument.Manifest.ToolPolicies;
            }
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(confirmation, JsonOptions));
            var result = await _gateway.ExecuteAsync(new ToolCall(Definition.Name, args.RootElement), cancellationToken).ConfigureAwait(false);
            return result.Succeeded ? result.Content : $"Plugin operation declined or failed: {result.Content}";
        }
        finally { _pending.TryRemove(requestId, out _); }
    }

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (!TryString(arguments, "request_id", out var requestId) || !TryString(arguments, "action", out var action) ||
            !TryString(arguments, "plugin_id", out var pluginId))
            return ToolResult.Failure("invalid_plugin_request", "Plugin operation arguments are invalid.");
        if (action == "install")
        {
            if (!_pending.TryGetValue(requestId, out var document) || document.Manifest.Id != pluginId)
                return ToolResult.Failure("plugin_install_not_authorized", "No matching user-requested installation is pending.");
            if (_host.GetRunningSessions().Any(session => session.Manifest.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase)))
                return ToolResult.Failure("plugin_running", "Stop the plugin before installing a new version of it.");
            try
            {
                await ((IPluginRegistry)_registry).RegisterAsync(document.Manifest, document.ResourceGrants, cancellationToken).ConfigureAwait(false);
                return ToolResult.Success($"Installed plugin '{document.Manifest.Name}'. Its process will still require confirmation each time it starts.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { return ToolResult.Failure("plugin_install_failed", $"Plugin installation failed: {exception.Message}"); }
        }
        if (action == "remove")
        {
            if (_host.GetRunningSessions().Any(session => session.Manifest.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase)))
                return ToolResult.Failure("plugin_running", "Stop the plugin before removing it.");
            var removed = await ((IPluginRegistry)_registry).UnregisterAsync(pluginId, cancellationToken).ConfigureAwait(false);
            return removed ? ToolResult.Success($"Removed plugin '{pluginId}'.") : ToolResult.Failure("plugin_not_installed", "Plugin is not installed.");
        }
        return ToolResult.Failure("invalid_plugin_action", "This tool accepts only install and remove operations.");
    }

    private async Task<PluginInstallDocument> ReadInstallDocumentAsync(string suppliedPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(suppliedPath);
        var root = Path.GetDirectoryName(fullPath) ?? throw new ArgumentException("Manifest path must include a parent directory.");
        var relative = Path.GetFileName(fullPath);
        var opened = _fileSystem.OpenRegularFileForRead(root, relative);
        if (opened.Status != RegularFileOpenStatus.Opened || opened.Stream is null)
            throw new IOException($"Manifest file could not be safely opened ({opened.Status}).");
        await using var stream = opened.Stream;
        if (stream.Length > 256 * 1024)
            throw new ArgumentException("Manifest exceeds the 256 KB limit.");
        var document = await JsonSerializer.DeserializeAsync<PluginInstallDocument>(stream, new JsonSerializerOptions(JsonOptions) { PropertyNameCaseInsensitive = true }, cancellationToken)
            .ConfigureAwait(false) ?? throw new JsonException("Manifest is empty.");
        ArgumentNullException.ThrowIfNull(document.Manifest);
        ArgumentNullException.ThrowIfNull(document.ResourceGrants);
        PluginManifestValidator.Validate(document.Manifest);
        PluginResourceGrantEvaluator.Validate(document.ResourceGrants);
        if (document.Manifest.Launch.EnvironmentVariables?.Any(entry => entry.Key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) || entry.Key.Contains("KEY", StringComparison.OrdinalIgnoreCase) || entry.Key.Contains("SECRET", StringComparison.OrdinalIgnoreCase)) == true)
            throw new ArgumentException("Secrets must not be stored in plugin manifests or environment variables.");
        return document;
    }

    private static bool TryString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString() ?? string.Empty;
        return value.Length > 0;
    }
}

public sealed record PluginInstallDocument(PluginManifest Manifest, IReadOnlyList<PluginResourceGrant> ResourceGrants);
