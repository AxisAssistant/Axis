namespace Axis.Core.Contracts;

public sealed record WebSearchResult(
    string Title,
    string Url,
    string Description,
    DateTimeOffset? PublishedAt = null,
    bool HasExplicitPublicationTimeZone = true,
    bool HasPublicationTimeOfDay = true);

public interface IWebSearchProvider
{
    Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int resultCount, CancellationToken cancellationToken);
}

public interface INewsSearchProvider
{
    Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, CancellationToken cancellationToken);
    Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, TimeSpan window, bool generalNews, CancellationToken cancellationToken);
}

public sealed class SearchProviderException(string message) : Exception(message);
