namespace Axis.Core.Infrastructure.Models;

/// <summary>Normalizes the optional reasoning-effort setting sent to OpenAI-compatible servers.</summary>
public static class ModelReasoningEffort
{
    private static readonly string[] SupportedValues = ["none", "low", "medium", "high"];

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
}
