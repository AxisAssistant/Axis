using System.Text.Json.Serialization;

namespace Axis.Core.Contracts.Plugins;

public enum PluginTransportKind
{
    Stdio
}

/// <summary>Describes how an out-of-process plugin is launched and reached by the host.</summary>
public sealed record PluginProcessLaunchSpec(
    string Command,
    IReadOnlyList<string> Arguments,
    PluginTransportKind Transport = PluginTransportKind.Stdio,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null);

/// <summary>Axis/user-selected handling for one tool discovered from the MCP server.</summary>
/// <remarks>
/// <c>risk</c> must be written out. Without the requirement, an entry that omits it would deserialize to
/// the enum's zero value, <see cref="ToolRisk.ReadOnly"/>, and skip the confirmation for unclassified tools.
/// </remarks>
public sealed record PluginToolPolicy(
    [property: JsonRequired] ToolRisk Risk,
    IReadOnlySet<string>? ExternalDataArguments = null);

/// <summary>Launch configuration and user-selected per-tool handling; tool names and schemas come from MCP.</summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    PluginProcessLaunchSpec Launch,
    IReadOnlyDictionary<string, PluginToolPolicy> ToolPolicies);
