namespace Axis.Core.Contracts.Plugins;

public enum PluginTransportKind
{
    Stdio,
    LocalSocket
}

/// <summary>Describes how an out-of-process plugin is launched and reached by the host.</summary>
public sealed record PluginProcessLaunchSpec(
    string Command,
    IReadOnlyList<string> Arguments,
    PluginTransportKind Transport = PluginTransportKind.Stdio,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null);

/// <summary>Declarative metadata, tools, and required permissions for an out-of-process plugin.</summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    PluginProcessLaunchSpec Launch,
    IReadOnlyList<PluginPermission> RequiredPermissions,
    IReadOnlyList<ToolDefinition> Tools,
    string? Protocol = null);
