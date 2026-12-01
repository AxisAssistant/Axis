using System.Globalization;

namespace Axis.Core.Infrastructure.Web;

/// <summary>A source publication date and how much of it the source actually specified.</summary>
/// <param name="Value">The parsed instant. Values without a time zone are read as UTC.</param>
/// <param name="HasExplicitTimeZone">False when the source omitted <c>Z</c>, <c>GMT</c>, or a numeric offset.</param>
/// <param name="HasTimeOfDay">False for date-only values such as <c>2026-11-29</c>.</param>
public readonly record struct PublicationDate(DateTimeOffset Value, bool HasExplicitTimeZone, bool HasTimeOfDay);

public enum PublicationRecency
{
    WithinLast24Hours,
    OutsideLast24Hours,
    /// <summary>The source date is too imprecise to tell; the article is kept but must not be presented as recent.</summary>
    Unverified
}

/// <summary>Applies a conservative last-day filter to source publication dates.</summary>
public static class NewsPublicationDatePolicy
{
    // A value without a time zone may be local time anywhere from UTC-12 to UTC+14.
    private static readonly TimeSpan EarliestOffset = TimeSpan.FromHours(14);
    private static readonly TimeSpan LatestOffset = TimeSpan.FromHours(12);
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromHours(1);
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public static bool IsWithinRequestedWindow(DateTimeOffset now, PublicationDate date, TimeSpan window)
    {
        return Classify(now, date, window) != PublicationRecency.OutsideLast24Hours;
    }

    public static PublicationRecency Classify(DateTimeOffset now, PublicationDate date, TimeSpan window)
    {
        if (window <= TimeSpan.Zero || window > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(window));
        if (date.HasExplicitTimeZone && date.HasTimeOfDay)
            return date.Value > now + FutureTolerance || date.Value < now - window
                ? PublicationRecency.OutsideLast24Hours
                : PublicationRecency.WithinLast24Hours;

        var earliest = date.Value - (date.HasExplicitTimeZone ? TimeSpan.Zero : EarliestOffset);
        var latest = date.Value + (date.HasExplicitTimeZone ? TimeSpan.Zero : LatestOffset) +
            (date.HasTimeOfDay ? TimeSpan.Zero : TimeSpan.FromDays(1));
        return latest < now - window || earliest > now + FutureTolerance
            ? PublicationRecency.OutsideLast24Hours
            : PublicationRecency.Unverified;
    }


public static PublicationRecency Classify(DateTimeOffset now, PublicationDate date)
    {
        if (date.HasExplicitTimeZone && date.HasTimeOfDay)
            return date.Value > now + FutureTolerance || date.Value < now - Window
                ? PublicationRecency.OutsideLast24Hours
                : PublicationRecency.WithinLast24Hours;

        // The true instant lies somewhere in [earliest, latest]. Drop the article only when that whole range is
        // outside the window; otherwise keep it as unverified, because the range is always wider than the window.
        var earliest = date.Value - (date.HasExplicitTimeZone ? TimeSpan.Zero : EarliestOffset);
        var latest = date.Value + (date.HasExplicitTimeZone ? TimeSpan.Zero : LatestOffset) +
            (date.HasTimeOfDay ? TimeSpan.Zero : TimeSpan.FromDays(1));
        return latest < now - Window || earliest > now + FutureTolerance
            ? PublicationRecency.OutsideLast24Hours
            : PublicationRecency.Unverified;
    }

    /// <summary>
    /// Parses a source publication date with the invariant culture. Values without a time zone
    /// (no <c>Z</c>, <c>GMT</c>, or numeric offset) are interpreted as UTC and flagged so callers can treat them
    /// as unverified.
    /// </summary>
    public static bool TryParsePublicationDate(string? text, out PublicationDate date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text) ||
            !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return false;

        // RoundtripKind leaves Kind as Unspecified only when the text carries no time-zone information.
        var hasExplicitTimeZone = parsed.Kind != DateTimeKind.Unspecified;
        var value = hasExplicitTimeZone
            ? new DateTimeOffset(parsed.ToUniversalTime(), TimeSpan.Zero)
            : new DateTimeOffset(parsed, TimeSpan.Zero);
        // Every accepted time-of-day format contains a colon; date-only formats do not.
        date = new(value, hasExplicitTimeZone, HasTimeOfDay: text.Contains(':'));
        return true;
    }
}
