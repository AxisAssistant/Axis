using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Axis.Core.Models;

namespace Axis.Core.Infrastructure.Web;

/// <summary>What is shown for a turn and what is kept in the conversation history. Both hold the same answer.</summary>
/// <param name="UsesModelText">
/// True when the answer carries the model's own text next to the grounded results, so an empty or cut-off model
/// reply makes the answer incomplete. False when the answer is built from tool results alone.
/// </param>
public sealed record TurnAnswer(string Display, string History, bool UsesModelText = false);

/// <summary>The publication window used for a turn's news results.</summary>
/// <param name="Window">The widest window any successful search in the turn used.</param>
/// <param name="IsMixed">True when the turn's searches used different windows.</param>
public readonly record struct NewsWindow(TimeSpan Window, bool IsMixed);

/// <summary>
/// Builds grounded answers for news turns from the turn's tool results, so the small local model cannot reword,
/// drop, or invent headlines. Article text read in the turn is untrusted. On a news question, a model summary of
/// an article is shown only when the user referred to a specific article, and always next to the search results;
/// otherwise only the grounded results are shown, with a note that a summary was withheld. Questions that are not
/// news questions keep the model's answer, as they do when no article is read.
/// </summary>
public static partial class NewsTurnAnswer
{
    private const string NewsSearchTool = "news_search";
    private const string ReadArticleTool = "read_news_article";
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromHours(1);

    private const string WithheldSummaryNote =
        "(An article was read, but its summary is not shown because the request did not name a specific article. " +
        "Ask, for example, \"summarize the first article\" to see one.)";

    // A Japanese request counts as an article request only with both an action and a reference to one article.
    private static readonly string[] JapaneseArticleActions =
    [
        "読んで", "読む", "読み上げ", "読みたい", "要約", "まとめ", "概要", "要点", "あらすじ", "詳しく", "詳細",
        "教えて", "掘り下げ", "深掘り", "説明", "解説", "本文", "全文", "中身", "内容", "書いて", "書かれて", "開いて", "見て", "見せて"
    ];

    private static readonly string[] JapaneseArticleTargets =
    [
        "記事", "それを", "これを", "それについて", "これについて", "それの", "これの",
        "このニュース", "そのニュース", "あのニュース", "上のニュース", "最初のニュース", "最後のニュース", "次のニュース", "前のニュース",
        "一番上のニュース", "トップのニュース", "先頭のニュース", "最初のやつ", "最初の件", "一番上のやつ"
    ];

    public static bool IsNewsQuestion(string text) =>
        text.Contains("news", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("headline", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("current events", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("ニュース", StringComparison.Ordinal) ||
        text.Contains("今日の", StringComparison.Ordinal) && text.Contains("出来事", StringComparison.Ordinal);

    /// <summary>
    /// True when the user asked for one specific article to be read, summarized, or explained. A verb alone
    /// ("summarize today's news") is not enough: the request must also point at an article, by naming it, by its
    /// position, by a pronoun, or by URL.
    /// </summary>
    public static bool IsArticleRequest(string text)
    {
        if (ArticleUrl().IsMatch(text))
            return true;
        if (EnglishArticleAction().IsMatch(text) && EnglishArticleTarget().IsMatch(text))
            return true;
        // A position such as 2つ目 names one result by itself; other references also need an action.
        return JapaneseOrdinalRequest().IsMatch(text) ||
               (JapaneseArticleActions.Any(marker => text.Contains(marker, StringComparison.Ordinal)) &&
                JapaneseArticleTargets.Any(marker => text.Contains(marker, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Returns the answer for a news turn, or null when the turn is not a news turn and the model's own answer applies.
    /// </summary>
    /// <param name="modelDisplay">The model answer as it would be shown, including any truncation notice.</param>
    /// <param name="modelHistory">The model answer as it would be kept in history, without notices.</param>
    /// <param name="stoppedByToolFailure">
    /// True when the orchestrator stopped the turn on a tool failure. When omitted, inferred from whether the model
    /// history matches the orchestrator's failure message.
    /// </param>
    public static TurnAnswer? Compose(
        string userText,
        IReadOnlyList<ConversationMessage> turnMessages,
        string modelDisplay,
        string modelHistory,
        DateTimeOffset now,
        bool? stoppedByToolFailure = null)
    {
        var readSucceeded = turnMessages.Any(message => IsToolMessage(message, ReadArticleTool) && ToolSucceeded(message));
        var readFailure = GetToolFailure(turnMessages, ReadArticleTool);
        var searchFailure = GetToolFailure(turnMessages, NewsSearchTool);
        var isNewsQuestion = IsNewsQuestion(userText);
        var isArticleRequest = IsArticleRequest(userText);

        // When a tool failure stopped the turn, the "model answer" is the orchestrator's failure message, not a
        // summary. It is replaced by a notice below rather than shown or kept as if the model had written it.
        var stoppedByRead = readFailure is not null && stoppedByToolFailure != false &&
            string.Equals(modelHistory, $"{ReadArticleTool} failed: {readFailure}", StringComparison.Ordinal);
        var stoppedBySearch = searchFailure is not null && stoppedByToolFailure != false &&
            string.Equals(modelHistory, $"{NewsSearchTool} failed: {searchFailure}", StringComparison.Ordinal);
        var stopped = stoppedByToolFailure ?? (stoppedByRead || stoppedBySearch);
        var shownModel = stopped ? string.Empty : modelDisplay;
        var keptModel = stopped ? string.Empty : modelHistory;

        // A failed read matters only when no read succeeded, or when it is what ended the turn.
        var reportReadFailure = readFailure is not null && (!readSucceeded || stoppedByRead);
        var readNotice = !reportReadFailure ? null
            : isArticleRequest ? $"I couldn't read the requested article: {readFailure}"
            : $"I couldn't read an article from the search results: {readFailure}";

        var newsList = isNewsQuestion || readSucceeded || readFailure is not null
            ? FormatNewsList(turnMessages, GetRequestedWindow(turnMessages), now)
            : null;

        if (newsList is null)
        {
            // No search succeeded in this turn, so there is nothing grounded to put next to the answer.
            if (readNotice is not null && (isArticleRequest || (isNewsQuestion && stoppedByRead)))
                return isArticleRequest
                    ? new(Join(shownModel, readNotice), Join(keptModel, readNotice), UsesModelText: !stopped)
                    : new(readNotice, readNotice);
            if (isNewsQuestion && searchFailure is not null)
                return new($"The news search failed: {searchFailure}", $"The news search failed: {searchFailure}");
            return null;
        }

        if (isNewsQuestion && !isArticleRequest)
        {
            // Nobody named an article: keep to the grounded results. An unrequested read that failed is not
            // reported; one that succeeded is mentioned so a wanted summary is not dropped without a word.
            var answer = readSucceeded && !string.IsNullOrWhiteSpace(keptModel) ? Join(newsList, WithheldSummaryNote) : newsList;
            return new(answer, answer);
        }

        if (!isNewsQuestion && !isArticleRequest && (readNotice is null ? stopped : !stoppedByRead))
            return null; // Not a news turn and nothing here improves on the model's own answer.

        return new(
            Join(Join(shownModel, readNotice), newsList),
            Join(Join(keptModel, readNotice), newsList),
            UsesModelText: !stopped);
    }

    /// <summary>
    /// The window of the turn's successful news searches. A search without <c>within_hours</c> used the default
    /// 24 hours; searches that failed or were skipped are not counted.
    /// </summary>
    public static NewsWindow GetRequestedWindow(IReadOnlyList<ConversationMessage> turnMessages)
    {
        // Match each tool result to the immediately preceding assistant tool-call round, so repeated IDs across
        // rounds (or even within the same round) resolve to their own call's arguments.
        var pendingCalls = new Dictionary<string, Queue<ModelToolCall>>(StringComparer.Ordinal);
        var windows = new HashSet<TimeSpan>();
        foreach (var message in turnMessages)
        {
            if (message.Role == "assistant" && message.ToolCalls is { Count: > 0 })
            {
                pendingCalls.Clear();
                foreach (var call in message.ToolCalls)
                {
                    if (call.Name != NewsSearchTool)
                        continue;
                    if (!pendingCalls.TryGetValue(call.Id, out var queue))
                        pendingCalls[call.Id] = queue = new Queue<ModelToolCall>();
                    queue.Enqueue(call);
                }
                continue;
            }

            if (!IsToolMessage(message, NewsSearchTool))
                continue;

            ModelToolCall? matchedCall = null;
            if (message.ToolCallId is { } id && pendingCalls.TryGetValue(id, out var matching) && matching.Count > 0)
                matchedCall = matching.Dequeue();

            if (ToolSucceeded(message))
                windows.Add(matchedCall is not null ? WindowOf(matchedCall) : DefaultWindow);
        }

        return windows.Count == 0 ? new(DefaultWindow, false) : new(windows.Max(), windows.Count > 1);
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

    /// <summary>The last real failure of a tool in the turn; calls skipped after an earlier failure are ignored.</summary>
    private static string? GetToolFailure(IReadOnlyList<ConversationMessage> turnMessages, string toolName)
    {
        string? lastFailure = null;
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
                    lastFailure = content.GetString();
            }
            catch (JsonException)
            {
            }
        }
        return lastFailure;
    }

    private static string Join(string? first, string? second) =>
        string.IsNullOrWhiteSpace(second) ? first ?? string.Empty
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

    [GeneratedRegex(
        @"\b(?:read|summari[sz]e|summary|tl;?dr|details?|explain|explanation|elaborate|overview|recap|breakdown|break\s+down|" +
        @"key\s+points|gist|in[- ]depth|more|expand|says?|open|check|full|entire|whole|about)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishArticleAction();

    [GeneratedRegex(
        @"\b(?:article|piece|link|url)\b|" +
        @"\b(?:this|that|first|second|third|fourth|fifth|[1-9](?:st|nd|rd|th)|next|previous|last)\s+(?:story|report|one|result|item)\b|" +
        @"\b(?:top|latest|main)\s+(?:one|result|item)\b|" +
        @"\b(?:story|report|result|item)\s+#?[1-9]\d*\b|" +
        @"\b(?:read|summari[sz]e|explain|open|check|expand\s+on|more\s+about|elaborate\s+on)\s+(?:it|that|this)\b|" +
        @"\bwhat\s+(?:does\s+)?(?:it|that|this)\s+says?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishArticleTarget();

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleUrl();

    [GeneratedRegex(@"(?:\d+|[０-９一二三四五六七八九十]+)(?:つ目|番目|件目|本目)", RegexOptions.CultureInvariant)]
    private static partial Regex JapaneseOrdinalRequest();
}
