using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Axis.Core.Models;

namespace Axis.Core.Infrastructure.Web;

/// <summary>What is shown for a turn and what is kept in the conversation history. Both hold the same answer.</summary>
public sealed record TurnAnswer(string Display, string History);

/// <summary>The publication window used for a turn's news results.</summary>
/// <param name="Window">The widest window any successful search in the turn used.</param>
/// <param name="IsMixed">True when the turn's searches used different windows.</param>
public readonly record struct NewsWindow(TimeSpan Window, bool IsMixed);

/// <summary>
/// Builds grounded answers for news turns from the turn's tool results, so the small local model cannot reword,
/// drop, or invent headlines. Article text read in the turn is untrusted; a model summary of it is shown only when
/// the user asked for an article to be read, and always next to the search results it came from.
/// </summary>
public static partial class NewsTurnAnswer
{
    private const string NewsSearchTool = "news_search";
    private const string ReadArticleTool = "read_news_article";
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromHours(1);

    private static readonly string[] JapaneseArticleRequests =
    [
        "読んで", "読み上げ", "要約", "詳しく", "詳細", "本文", "記事の内容", "この記事", "その記事", "あの記事", "最初の記事", "1つ目の記事"
    ];

    public static bool IsNewsQuestion(string text) =>
        text.Contains("news", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("headline", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("current events", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("ニュース", StringComparison.Ordinal) ||
        text.Contains("今日の", StringComparison.Ordinal) && text.Contains("出来事", StringComparison.Ordinal);

    /// <summary>True when the user asked for an article to be read, summarized, or explained.</summary>
    public static bool IsArticleRequest(string text) =>
        EnglishArticleRequest().IsMatch(text) ||
        JapaneseArticleRequests.Any(marker => text.Contains(marker, StringComparison.Ordinal));

    /// <summary>
    /// Returns the answer for a news turn, or null when the turn is not a news turn and the model's own answer applies.
    /// </summary>
    /// <param name="modelDisplay">The model answer as it would be shown, including any truncation notice.</param>
    /// <param name="modelHistory">The model answer as it would be kept in history, without notices.</param>
    public static TurnAnswer? Compose(
        string userText,
        IReadOnlyList<ConversationMessage> turnMessages,
        string modelDisplay,
        string modelHistory,
        DateTimeOffset now)
    {
        var articleRead = turnMessages.Any(message => IsToolMessage(message, ReadArticleTool) && ToolSucceeded(message));
        var articleFailure = articleRead ? null : GetToolFailure(turnMessages, ReadArticleTool);
        var isNewsQuestion = IsNewsQuestion(userText);
        var newsList = isNewsQuestion || articleRead || articleFailure is not null
            ? FormatNewsList(turnMessages, GetRequestedWindow(turnMessages), now)
            : null;

        if (articleRead)
        {
            // Without search results there is nothing grounded to show instead, so the model answer stands.
            if (newsList is null)
                return null;
            // The model chose to read an article nobody asked for; keep to the grounded results.
            if (!IsArticleRequest(userText))
                return new(newsList, newsList);
            return new(Join(modelDisplay, newsList), Join(modelHistory, newsList));
        }

        if (articleFailure is not null)
        {
            // A failed read stops the turn, so the model answer is only the orchestrator's failure notice.
            var notice = $"I couldn't read the requested article: {articleFailure}";
            var answer = Join(notice, newsList);
            return new(answer, answer);
        }

        if (!isNewsQuestion)
            return null;
        if (newsList is not null)
            return new(newsList, newsList);
        var searchFailure = GetToolFailure(turnMessages, NewsSearchTool);
        return searchFailure is null ? null : new($"The news search failed: {searchFailure}", $"The news search failed: {searchFailure}");
    }

    /// <summary>
    /// The window of the turn's successful news searches. A search without <c>within_hours</c> used the default
    /// 24 hours; searches that failed or were skipped are not counted.
    /// </summary>
    public static NewsWindow GetRequestedWindow(IReadOnlyList<ConversationMessage> turnMessages)
    {
        var calls = new Dictionary<string, ModelToolCall>(StringComparer.Ordinal);
        foreach (var call in turnMessages.Where(message => message.Role == "assistant")
                     .SelectMany(message => message.ToolCalls ?? Array.Empty<ModelToolCall>())
                     .Where(call => call.Name == NewsSearchTool))
            calls.TryAdd(call.Id, call); // A server may repeat IDs; the first call with an ID wins.

        var windows = turnMessages
            .Where(message => IsToolMessage(message, NewsSearchTool) && ToolSucceeded(message))
            .Select(message => calls.TryGetValue(message.ToolCallId ?? string.Empty, out var call) ? WindowOf(call) : DefaultWindow)
            .Distinct()
            .ToArray();
        return windows.Length == 0 ? new(DefaultWindow, false) : new(windows.Max(), windows.Length > 1);
    }

    /// <summary>Formats the turn's news results, or returns null when no news search succeeded.</summary>
    public static string? FormatNewsList(IReadOnlyList<ConversationMessage> turnMessages, NewsWindow requested, DateTimeOffset now)
    {
        var newsToolMessages = turnMessages.Where(message => IsToolMessage(message, NewsSearchTool) && ToolSucceeded(message)).ToArray();
        if (newsToolMessages.Length == 0)
            return null;

        var window = requested.Window;
        var articles = new List<(string Title, string Url, string? Description, PublicationDate? PublishedAt, bool IsVerified)>();
        var knownUrls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in newsToolMessages)
        {
            try
            {
                using var envelope = JsonDocument.Parse(message.Content);
                if (!envelope.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                    continue;
                using var results = JsonDocument.Parse(content.GetString()!);
                if (results.RootElement.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in results.RootElement.EnumerateArray())
                {
                    var title = item.TryGetProperty("Title", out var titleElement) ? titleElement.GetString() : null;
                    var url = item.TryGetProperty("Url", out var urlElement) ? urlElement.GetString() : null;
                    var description = item.TryGetProperty("Description", out var descriptionElement) ? descriptionElement.GetString() : null;
                    PublicationDate? publishedAt = null;
                    if (item.TryGetProperty("PublishedAt", out var publishedElement) &&
                        publishedElement.ValueKind == JsonValueKind.String &&
                        NewsPublicationDatePolicy.TryParsePublicationDate(publishedElement.GetString(), out var parsedDate))
                    {
                        // The serialized value always carries an offset, so precision comes from the provider's flags.
                        publishedAt = parsedDate with
                        {
                            HasExplicitTimeZone = ReadFlag(item, "HasExplicitPublicationTimeZone"),
                            HasTimeOfDay = ReadFlag(item, "HasPublicationTimeOfDay")
                        };
                    }
                    var recency = publishedAt is { } date
                        ? NewsPublicationDatePolicy.Classify(now, date, window)
                        : PublicationRecency.Unverified;
                    if (recency == PublicationRecency.OutsideLast24Hours)
                        continue;
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url) && knownUrls.Add(url))
                        articles.Add((title, url, description, publishedAt,
                            publishedAt is { HasExplicitTimeZone: true, HasTimeOfDay: true } d &&
                            d.Value <= now + FutureTolerance && d.Value >= now - window));
                }
            }
            catch (JsonException)
            {
                // Malformed tool output is omitted; the surrounding tool result remains available in the transcript.
            }
        }

        var hours = window.TotalHours.ToString("0.##", CultureInfo.InvariantCulture);
        var windowText = requested.IsMixed ? $"requested windows (up to {hours} hours)" : $"requested {hours} hour window";
        if (articles.Count == 0)
            return $"I couldn't verify any news articles within the {windowText}. Try a shorter or more specific query.";

        // Verified articles first (OrderBy is stable, so search ranking is kept within each group).
        var shownArticles = articles.OrderByDescending(article => article.IsVerified).Take(4).ToArray();
        var output = new StringBuilder(shownArticles.All(article => article.IsVerified)
            ? $"I can't determine a single biggest story from search ranking alone. Here are articles with source dates within the {windowText}:"
            : $"I can't verify that every result is within the {windowText} because some sources omit dates or time zones. Here are matching search results:");
        foreach (var article in shownArticles)
        {
            output.AppendLine().Append("- ").Append(article.Title);
            if (article.PublishedAt is { } publishedAt)
                output.Append(" (").Append(FormatPublicationDate(publishedAt)).Append(')');
            output.Append(" — ").Append(article.Url);
            if (!string.IsNullOrWhiteSpace(article.Description))
                output.AppendLine().Append("  ").Append(article.Description[..Math.Min(article.Description.Length, 350)]);
        }
        return output.ToString();
    }

    private static TimeSpan WindowOf(ModelToolCall call) =>
        call.Arguments.ValueKind == JsonValueKind.Object &&
        call.Arguments.TryGetProperty("within_hours", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var hours) && hours is >= 1 and <= 8760
            ? TimeSpan.FromHours(hours)
            : DefaultWindow;

    private static bool IsToolMessage(ConversationMessage message, string toolName) =>
        message.Role == "tool" && message.ToolName == toolName;

    private static bool ToolSucceeded(ConversationMessage toolMessage)
    {
        try
        {
            using var envelope = JsonDocument.Parse(toolMessage.Content);
            return envelope.RootElement.TryGetProperty("succeeded", out var succeeded) && succeeded.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The first real failure of a tool in the turn; calls skipped after an earlier failure are ignored.</summary>
    private static string? GetToolFailure(IReadOnlyList<ConversationMessage> turnMessages, string toolName)
    {
        foreach (var message in turnMessages.Where(message => IsToolMessage(message, toolName) && !ToolSucceeded(message)))
        {
            try
            {
                using var envelope = JsonDocument.Parse(message.Content);
                var root = envelope.RootElement;
                if (root.TryGetProperty("errorCode", out var errorCode) && errorCode.ValueKind == JsonValueKind.String &&
                    errorCode.GetString() == "turn_stopped")
                    continue;
                if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    return content.GetString();
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static string Join(string first, string? second) =>
        string.IsNullOrWhiteSpace(second) ? first
        : string.IsNullOrWhiteSpace(first) ? second
        : $"{first.TrimEnd()}\n\n{second}";

    private static bool ReadFlag(JsonElement item, string name) =>
        !item.TryGetProperty(name, out var flag) || flag.ValueKind != JsonValueKind.False;

    private static string FormatPublicationDate(PublicationDate date)
    {
        if (!date.HasTimeOfDay)
            return date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ", time unknown";
        if (!date.HasExplicitTimeZone)
            return date.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ", time zone unknown";
        return date.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"\b(?:read|summari[sz]e|summary|tl;?dr|details?|explain|full\s+(?:story|article|text))\b|\b(?:this|that|first|second)\s+(?:article|story)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishArticleRequest();
}
