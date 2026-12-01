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
        => await SearchCoreAsync(query, resultCount, newsOnly: false, newsDays: 0, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, CancellationToken cancellationToken)
        => await SearchNewsAsync(query, resultCount, TimeSpan.FromHours(24), false, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<WebSearchResult>> SearchNewsAsync(string query, int resultCount, TimeSpan window, bool generalNews, CancellationToken cancellationToken)
    {
        if (window <= TimeSpan.Zero || window > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(window));
        var effectiveQuery = generalNews ? WithGossipExclusions(query) : query;
        var fallbackBase = BuildNewsFallbackQuery(query);
        var rangeDays = (int)Math.Ceiling(window.TotalDays);
        var results = await SearchCoreAsync(effectiveQuery, 5, true, rangeDays, cancellationToken).ConfigureAwait(false);
        var filtered = FilterByWindow(results, window);
        if (filtered.Count > 0) return filtered.Take(resultCount).ToArray();
        var fallbackQuery = generalNews ? WithGossipExclusions(fallbackBase) : fallbackBase;
        return fallbackQuery.Equals(effectiveQuery, StringComparison.OrdinalIgnoreCase) ? filtered :
            FilterByWindow(await SearchCoreAsync(fallbackQuery, 5, true, rangeDays, cancellationToken).ConfigureAwait(false), window).Take(resultCount).ToArray();
    }

    /// <summary>Adds the gossip exclusions only when the query stays within the provider limits with them.</summary>
    private static string WithGossipExclusions(string query)
    {
        var extended = query + " -gossip -celebrity -tabloid";
        return extended.Length <= MaxQueryLength &&
               extended.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= MaxWords
            ? extended
            : query;
    }

    private static IReadOnlyList<WebSearchResult> FilterByWindow(IReadOnlyList<WebSearchResult> results, TimeSpan window) =>
        results.Where(result => result.PublishedAt is null ||
            NewsPublicationDatePolicy.IsWithinRequestedWindow(DateTimeOffset.UtcNow,
                new PublicationDate(result.PublishedAt.Value, result.HasExplicitPublicationTimeZone, result.HasPublicationTimeOfDay), window)).ToArray();

    private static string BuildNewsFallbackQuery(string query)
    {
        var language = DetectQueryLanguage(query);
        var text = language == QueryLanguage.Japanese ? StripJapaneseFillers(query) : query;
        var subject = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim('?', ',', '.', ':', ';', '!', '\'', '"', '(', ')').Replace("'s", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("’s", string.Empty, StringComparison.OrdinalIgnoreCase))
            // CJK words carry meaning in one character (円, 米, 雨), so only short Latin words are dropped.
            .Where(word => (word.Length > 1 || (word.Length == 1 && !char.IsAscii(word[0]))) &&
                           !word.All(char.IsDigit) && !NewsQueryStopWords.Contains(word))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();
        var fallback = string.Join(' ', subject);
        switch (language)
        {
            case QueryLanguage.Japanese:
                if (fallback.Length == 0)
                    return "ニュース";
                return fallback.Contains("ニュース", StringComparison.Ordinal) ? fallback : fallback + " ニュース";
            case QueryLanguage.English:
                if (fallback.Length == 0)
                    return "news today";
                if (!fallback.Contains("news", StringComparison.OrdinalIgnoreCase))
                    fallback += " news";
                if (!fallback.Contains("today", StringComparison.OrdinalIgnoreCase))
                    fallback += " today";
                return fallback;
            default:
                // Other languages: drop filler words only; adding English or Japanese terms would change the language.
                return fallback.Length == 0 ? query : fallback;
        }
    }

    private enum QueryLanguage { English, Japanese, Other }

    // Kana is unique to Japanese; kanji alone may be Chinese, so it does not count.
    // Latin-script queries (including café or Japan’s) stay on the English path.
    private static QueryLanguage DetectQueryLanguage(string text) =>
        text.Any(character => character is >= '\u3040' and <= '\u30ff') ? QueryLanguage.Japanese
        : text.All(character => !char.IsLetter(character) || IsLatinLetter(character)) ? QueryLanguage.English
        : QueryLanguage.Other;

    private static bool IsLatinLetter(char character) =>
        character <= '\u024f' || character is >= '\u1e00' and <= '\u1eff';

    /// <summary>
    /// Removes request and time phrases from unsegmented Japanese text, then splits on punctuation and on
    /// particles that sit between non-hiragana words, e.g. 「今日の日本のニュースを教えて」 becomes 「 日本 」.
    /// </summary>
    private static string StripJapaneseFillers(string query)
    {
        var builder = new System.Text.StringBuilder(query.Length);
        for (var index = 0; index < query.Length; index++)
        {
            var character = query[index];
            // Keep hyphens and dots inside ASCII terms such as COVID-19 or Web3.0.
            var joinsAsciiTerm = character is '-' or '.' && index > 0 && index < query.Length - 1 &&
                char.IsAsciiLetterOrDigit(query[index - 1]) && char.IsAsciiLetterOrDigit(query[index + 1]);
            builder.Append(!joinsAsciiTerm && (char.IsPunctuation(character) || char.IsSymbol(character)) ? ' ' : character);
        }
        var text = builder.ToString();
        foreach (var phrase in JapaneseNewsFillerPhrases)
            text = text.Replace(phrase, " ", StringComparison.Ordinal);
        return JapaneseParticleRun.Replace(text, " ");
    }

    private static readonly string[] JapaneseNewsFillerPhrases =
    [
        // Longest first, so shorter phrases do not split longer ones. Katakana words that also occur inside other
        // words (トップ in ストップ or デスクトップ) are left out.
        "教えてください", "ありましたか", "知りたいです", "ありますか", "でしょうか", "ヘッドライン",
        "について", "知りたい", "ありました", "あった", "ください", "ですか", "教えて",
        "ニュース", "出来事", "見出し", "最新", "最近", "速報", "話題", "今日", "本日", "昨日", "主な", "何が", "何か"
    ];

    // A run of particles bordered by non-hiragana text (or the ends) separates words; particles inside
    // hiragana words, such as the と in ひと, are left alone.
    private static readonly System.Text.RegularExpressions.Regex JapaneseParticleRun = new(
        @"(?<!\p{IsHiragana})[のをはがにでとへやも]+(?!\p{IsHiragana})",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private async Task<IReadOnlyList<WebSearchResult>> SearchCoreAsync(
        string query, int resultCount, bool newsOnly, int newsDays, CancellationToken cancellationToken)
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
                (newsOnly ? $"&categories=news&time_range={(newsDays <= 1 ? "day" : newsDays <= 7 ? "week" : newsDays <= 30 ? "month" : "year")}" : string.Empty)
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
            var publishedAt = GetPublicationDate(item, "publishedDate");
            if (title is null || urlText is null || !Uri.TryCreate(urlText, UriKind.Absolute, out var resultUri) ||
                resultUri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(resultUri.UserInfo))
                continue;
            var descriptionLimit = newsOnly ? 350 : 1_200;
            output.Add(new(title[..Math.Min(title.Length, 300)], resultUri.AbsoluteUri,
                description is null ? string.Empty : description[..Math.Min(description.Length, descriptionLimit)],
                publishedAt?.Value, publishedAt?.HasExplicitTimeZone ?? true, publishedAt?.HasTimeOfDay ?? true));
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

    private static PublicationDate? GetPublicationDate(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        NewsPublicationDatePolicy.TryParsePublicationDate(value.GetString(), out var parsed)
            ? parsed
            : null;
}
