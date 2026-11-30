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
}
