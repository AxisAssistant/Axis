namespace Axis.Core.Infrastructure.Models;

/// <summary>Resolves the optional reasoning-effort setting sent to OpenAI-compatible servers.</summary>
public static class ModelReasoningEffort
{
    /// <summary>Setting value that sends no <c>reasoning_effort</c> field at all.</summary>
    public const string Omit = "omit";

    /// <summary>Used when nothing is configured, so local models answer without thinking.</summary>
    public const string Default = "none";

    private static readonly string[] SupportedValues = ["none", "low", "medium", "high", Omit];

    /// <summary>
    /// Returns <c>true</c> when <paramref name="value"/> is unset, blank, or a supported value
    /// (case-insensitive, surrounding whitespace ignored). Blank values normalize to <c>null</c>.
    /// </summary>
    public static bool TryNormalize(string? value, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var candidate = value.Trim().ToLowerInvariant();
        if (!SupportedValues.Contains(candidate, StringComparer.Ordinal))
            return false;

        normalized = candidate;
        return true;
    }

    /// <summary>
    /// Combines <c>AXIS_MODEL_REASONING_EFFORT</c> and the legacy <c>AXIS_MODEL_THINKING</c> alias into the value
    /// to send. <paramref name="requestValue"/> is <c>null</c> when the field must be omitted.
    /// </summary>
    public static bool TryResolve(string? effortSetting, string? thinkingSetting, out string? requestValue)
    {
        requestValue = null;
        if (!TryNormalize(effortSetting, out var effort))
            return false;
        if (effort is null && bool.TryParse(thinkingSetting?.Trim(), out var thinkingEnabled) && thinkingEnabled)
            effort = "high";
        effort ??= Default;
        requestValue = effort == Omit ? null : effort;
        return true;
    }
}
