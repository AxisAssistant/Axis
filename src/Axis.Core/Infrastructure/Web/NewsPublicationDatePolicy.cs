using System.Globalization;

namespace Axis.Core.Infrastructure.Web;

/// <summary>Applies a conservative last-day filter to source publication dates.</summary>
public static class NewsPublicationDatePolicy
{
    public static bool IsOutsideLast24Hours(
        DateTimeOffset now,
        DateTimeOffset publishedAt,
        bool hasExplicitTimeZone)
    {
        if (!hasExplicitTimeZone && publishedAt > now.AddHours(1))
            return false;

        return publishedAt > now.AddHours(1) || publishedAt < now.AddHours(-24);
    }

    /// <summary>
    /// Parses a source publication date with the invariant culture. Values without a time zone
    /// (no <c>Z</c>, <c>GMT</c>, or numeric offset) are interpreted as UTC and reported through
    /// <paramref name="hasExplicitTimeZone"/> so callers can treat them as unverified.
    /// </summary>
    public static bool TryParsePublicationDate(string? text, out DateTimeOffset publishedAt, out bool hasExplicitTimeZone)
    {
        publishedAt = default;
        hasExplicitTimeZone = false;
        if (string.IsNullOrWhiteSpace(text) ||
            !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return false;

        // RoundtripKind leaves Kind as Unspecified only when the text carries no time-zone information.
        hasExplicitTimeZone = parsed.Kind != DateTimeKind.Unspecified;
        publishedAt = parsed.Kind switch
        {
            DateTimeKind.Unspecified => new DateTimeOffset(parsed, TimeSpan.Zero),
            _ => new DateTimeOffset(parsed.ToUniversalTime(), TimeSpan.Zero),
        };
        return true;
    }
}
