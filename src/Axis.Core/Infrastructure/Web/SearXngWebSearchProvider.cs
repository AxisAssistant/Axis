using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Web;

/// <summary>Searches the user's loopback-hosted SearXNG instance.</summary>
public sealed class SearXngWebSearchProvider : IWebSearchProvider, INewsSearchProvider
{
    private const int MaxQueryLength = 600;
    private const int MaxWords = 75;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);
    private static readonly HashSet<string> NewsQueryStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "about", "are", "biggest", "breaking", "current", "day", "for", "happened", "happening",
        "headline", "headlines", "in", "is", "january", "february", "march", "april", "may", "june", "july",
        "august", "september", "october", "november", "december", "latest", "major", "news", "of", "on",
        "recent", "story", "stories", "the", "this", "today", "top", "what", "were", "yesterday",
        "ニュース", "今日", "今日の", "最新", "速報", "出来事", "ニュースは", "ニュースを", "教えて"
    };
    public static Uri DefaultEndpoint { get; } = new("http://127.0.0.1:8888/");

    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;

    public SearXngWebSearchProvider(HttpClient httpClient, Uri? endpoint = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _baseUri = NormalizeEndpoint(endpoint ?? DefaultEndpoint);
    }

    public static Uri ParseEndpoint(string? configuredEndpoint)
    {
        if (string.IsNullOrWhiteSpace(configuredEndpoint))
            return DefaultEndpoint;
        if (!Uri.TryCreate(configuredEndpoint, UriKind.Absolute, out var endpoint))
            throw new ArgumentException("AXIS_SEARXNG_ENDPOINT must be an absolute loopback URL.", nameof(configuredEndpoint));
        return NormalizeEndpoint(endpoint);
    }

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int resultCount, CancellationToken cancellationToken)
        => await SearchCoreAsync(query, resultCount, newsOnly: false, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, CancellationToken cancellationToken)
    {
        var results = await SearchCoreAsync(query, resultCount, newsOnly: true, cancellationToken).ConfigureAwait(false);
        if (results.Count > 0)
            return results;

        var fallbackQuery = BuildNewsFallbackQuery(query);
        return fallbackQuery.Equals(query, StringComparison.OrdinalIgnoreCase)
            ? results
            : await SearchCoreAsync(fallbackQuery, resultCount, newsOnly: true, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildNewsFallbackQuery(string query)
    {
        var subject = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim('?', ',', '.', ':', ';', '!', '\'', '"', '(', ')').Replace("'s", string.Empty, StringComparison.OrdinalIgnoreCase))
            .Where(word => word.Length > 1 && !word.All(char.IsDigit) && !NewsQueryStopWords.Contains(word))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();
        var fallback = string.Join(' ', subject);
        if (fallback.Length == 0)
            return ContainsJapanese(query) ? "ニュース" : "news today";
        if (ContainsJapanese(query))
        {
            if (!fallback.Contains("ニュース", StringComparison.Ordinal))
                fallback += " ニュース";
        }
        else
        {
            if (!fallback.Contains("news", StringComparison.OrdinalIgnoreCase))
                fallback += " news";
            if (!fallback.Contains("today", StringComparison.OrdinalIgnoreCase))
                fallback += " today";
        }
        return fallback;
    }

    private static bool ContainsJapanese(string text) => text.Any(character =>
        character is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff');

    private async Task<IReadOnlyList<WebSearchResult>> SearchCoreAsync(
        string query, int resultCount, bool newsOnly, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Length > MaxQueryLength || query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > MaxWords)
            throw new ArgumentException($"Search query must be at most {MaxQueryLength} characters and {MaxWords} words.", nameof(query));
        if (resultCount is < 1 or > 5)
            throw new ArgumentOutOfRangeException(nameof(resultCount), "Axis limits each search to five results.");

        var endpoint = new Uri(_baseUri, "search");
        var builder = new UriBuilder(endpoint)
        {
            Query = $"q={Uri.EscapeDataString(query)}&format=json" +
                (newsOnly ? "&categories=news&time_range=day" : string.Empty)
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("Axis/0.1 (local SearXNG client)");

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new SearchProviderException($"Local SearXNG returned HTTP {(int)response.StatusCode} at {_baseUri}.");

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
            cancellationToken: timeout.Token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new SearchProviderException("Local SearXNG did not return a JSON results array. Check its search.formats setting.");

        var output = new List<WebSearchResult>();
        foreach (var item in results.EnumerateArray().Take(resultCount))
        {
            var title = GetString(item, "title");
            var description = GetString(item, "content");
            var urlText = GetString(item, "url");
            var publishedAt = GetDateTimeOffset(item, "publishedDate", out var hasExplicitPublicationTimeZone);
            if (title is null || urlText is null || !Uri.TryCreate(urlText, UriKind.Absolute, out var resultUri) ||
                resultUri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(resultUri.UserInfo))
                continue;
            var descriptionLimit = newsOnly ? 350 : 1_200;
            output.Add(new(title[..Math.Min(title.Length, 300)], resultUri.AbsoluteUri,
                description is null ? string.Empty : description[..Math.Min(description.Length, descriptionLimit)],
                publishedAt, hasExplicitPublicationTimeZone));
        }
        return output;
    }

    private static Uri NormalizeEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || !endpoint.IsLoopback ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException("SearXNG must use an HTTP(S) loopback endpoint without credentials, query, or fragment.", nameof(endpoint));
        return endpoint.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? endpoint
            : new Uri(endpoint.AbsoluteUri + "/", UriKind.Absolute);
    }

    private static string? GetString(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? GetDateTimeOffset(JsonElement item, string name, out bool hasExplicitTimeZone)
    {
        hasExplicitTimeZone = false;
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            return null;

        var text = value.GetString()!;
        var timeStart = text.IndexOfAny(['T', 't', ' ']);
        hasExplicitTimeZone = text.EndsWith('Z') || text.EndsWith('z') ||
            (timeStart >= 0 && text.IndexOfAny(['+', '-'], timeStart) >= 0);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }
}
