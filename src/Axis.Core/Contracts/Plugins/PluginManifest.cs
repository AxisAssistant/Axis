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

/// <summary>Axis-owned classification for an MCP tool. Missing entries always require confirmation.</summary>
public sealed record PluginToolClassification(string Name, ToolRisk Risk, IReadOnlySet<string>? ExternalDataArguments = null);

/// <summary>Declarative metadata, launch settings, and locally classified permissions for a plugin. Tool names and schemas are discovered from MCP at runtime.</summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    PluginProcessLaunchSpec Launch,
    IReadOnlyList<PluginPermission> RequiredPermissions,
    string? Protocol = null,
    IReadOnlyList<PluginToolClassification>? ToolClassifications = null);
