using System.Text.RegularExpressions;
using Axis.Core.Contracts.Plugins;

namespace Axis.Core.Infrastructure.Plugins;

internal static partial class PluginManifestValidator
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableNamePattern();

    // The sandbox points these at the plugin's private profile directory, replacing any supplied value.
    // They are rejected so that the launch confirmation never shows a value the plugin will not receive.
    private static readonly HashSet<string> SandboxOwnedEnvironmentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "LOCALAPPDATA", "APPDATA", "USERPROFILE", "HOME", "TEMP", "TMP"
    };

    public static void Validate(PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(manifest.Id) || !IdPattern().IsMatch(manifest.Id))
            throw new ArgumentException("Plugin ID must use 1–128 letters, digits, dots, underscores or hyphens.", nameof(manifest));
        ValidateText(manifest.Name, 128, "Plugin name");
        ValidateText(manifest.Version, 64, "Plugin version");
        ValidateText(manifest.Description, 1024, "Plugin description", allowEmpty: true);
        ArgumentNullException.ThrowIfNull(manifest.Launch);
        ValidateText(manifest.Launch.Command, 4096, "Plugin command");
        if (manifest.Launch.Arguments is null || manifest.Launch.Arguments.Count > 64 ||
            manifest.Launch.Arguments.Any(argument => argument is null || argument.Length > 16_384 || argument.Any(char.IsControl)))
            throw new ArgumentException("Plugin arguments are invalid or exceed the configured limits.", nameof(manifest));
        if (manifest.Launch.WorkingDirectory is { } directory)
            ValidateText(directory, 4096, "Plugin working directory");
        if (manifest.Launch.EnvironmentVariables?.Count > 32 ||
            manifest.Launch.EnvironmentVariables?.Any(entry => string.IsNullOrWhiteSpace(entry.Key) ||
                !EnvironmentVariableNamePattern().IsMatch(entry.Key) ||
                entry.Value is null || entry.Value.Length > 8192 || entry.Value.Any(char.IsControl) ||
                entry.Key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Contains("CREDENTIAL", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Contains("AUTH", StringComparison.OrdinalIgnoreCase)) == true)
            throw new ArgumentException("Plugin environment variables are invalid or exceed the configured limits.", nameof(manifest));
        if (manifest.Launch.EnvironmentVariables?.Keys.FirstOrDefault(SandboxOwnedEnvironmentVariables.Contains) is { } sandboxOwned)
            throw new ArgumentException(
                $"Plugin environment variable '{sandboxOwned}' is set by the sandbox and cannot be supplied by a manifest.", nameof(manifest));
        if (!Enum.IsDefined(manifest.Launch.Transport) || manifest.Launch.Transport != PluginTransportKind.Stdio)
            throw new NotSupportedException("Only MCP stdio plugin transport is supported.");
        ArgumentNullException.ThrowIfNull(manifest.ToolPolicies);
        if (manifest.ToolPolicies.Count > 256 || manifest.ToolPolicies.Any(pair => string.IsNullOrWhiteSpace(pair.Key) ||
                pair.Key.Length > 128 || pair.Key.Any(char.IsControl) || pair.Value is null ||
                !Enum.IsDefined(pair.Value.Risk) || PluginPermissionEvaluator.IsProhibitedRisk(pair.Value.Risk) ||
                pair.Value.ExternalDataArguments?.Any(argument => string.IsNullOrWhiteSpace(argument) || argument.Length > 128 || argument.Any(char.IsControl)) == true))
            throw new ArgumentException("Plugin tool policies are invalid or exceed the configured limits.", nameof(manifest));
    }

    private static void ValidateText(string? value, int maxLength, string label, bool allowEmpty = false)
    {
        if ((string.IsNullOrWhiteSpace(value) && !allowEmpty) || value is null || value.Length > maxLength || value.Any(char.IsControl))
            throw new ArgumentException($"{label} is empty, contains control characters or exceeds {maxLength} characters.");
    }
}
