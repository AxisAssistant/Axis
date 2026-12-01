using System.Net;
using System.Text.RegularExpressions;

namespace Axis.Core.Infrastructure.Web;

public static partial class NewsTextPolicy
{
    public static string ConciseHeadline(string title)
    {
        var cleaned = Regex.Replace(title, @"(?:https?://|www\.)[A-Za-z0-9._~:/?#\[\]@!$&'()*+,;=%-]+", string.Empty, RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim(' ', '-', '—', '|', ':');
        if (cleaned.Length == 0)
        {
            var urlMatch = Regex.Match(title, @"(?:https?://|www\.)[A-Za-z0-9._~:/?#\[\]@!$&'()*+,;=%-]+", RegexOptions.IgnoreCase);
            if (urlMatch.Success && Uri.TryCreate(urlMatch.Value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + urlMatch.Value : urlMatch.Value, UriKind.Absolute, out var uri))
                cleaned = uri.Host;
        }
        return cleaned.Length <= 120 ? cleaned : cleaned[..117].TrimEnd() + "…";
    }

    private const int MinimumArticleCharacters = 200;

    public static string HtmlToText(string html, int maxCharacters = 12_000)
    {
        if (maxCharacters <= 0)
            return string.Empty;
        var cleaned = Regex.Replace(html, @"<!--[\s\S]*?-->", " ", RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        cleaned = RemoveElements(cleaned, "script", "style");
        // The whole-page text drops every header; inside the chosen element the header is kept, because that is
        // where most sites put the article's headline, byline, and date.
        var pageText = ToPlainText(RemoveElements(cleaned, "nav", "footer", "header", "aside"));

        // <main> comes before <article>, so a page whose body sits in <main> with related <article> cards keeps
        // the body. A candidate must be a real body: at least 200 characters, or a fair share of a short page.
        bool IsBody(string text) => text.Length >= MinimumArticleCharacters || (text.Length > 0 && text.Length * 5 >= pageText.Length);
        foreach (var tag in new[] { "main", "article" })
        {
            var candidates = ExtractTopLevelElements(cleaned, tag)
                .Select(inner => ToPlainText(RemoveElements(inner, "nav", "footer", "aside")))
                .Where(IsBody)
                .ToArray();
            if (candidates.Length == 0)
                continue;
            // The story comes first in document order; a longer block further down is usually comments or related
            // stories. Only when no block is substantial does the longest one win.
            var body = candidates.FirstOrDefault(text => text.Length >= MinimumArticleCharacters)
                       ?? candidates.MaxBy(text => text.Length)!;
            return body[..Math.Min(body.Length, maxCharacters)];
        }
        return pageText[..Math.Min(pageText.Length, maxCharacters)];
    }

    private static string RemoveElements(string html, params string[] tags)
    {
        foreach (var tag in tags)
            html = Regex.Replace(html, $@"<{tag}\b[^>]*>[\s\S]*?</{tag}\s*>", " ", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        return html;
    }

    private static List<string> ExtractTopLevelElements(string html, string tag)
    {
        var results = new List<string>();
        var depth = 0;
        var contentStart = -1;
        var matches = Regex.Matches(html, $@"<(/?){tag}(?:\s[^>]*)?>",
            RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        foreach (Match match in matches)
        {
            var isClosing = match.Groups[1].Length > 0;
            if (!isClosing)
            {
                if (match.Value.EndsWith("/>", StringComparison.Ordinal))
                    continue;
                if (depth == 0)
                    contentStart = match.Index + match.Length;
                depth++;
            }
            else if (depth > 0)
            {
                depth--;
                if (depth == 0 && contentStart >= 0)
                {
                    results.Add(html[contentStart..match.Index]);
                    contentStart = -1;
                }
            }
        }
        return results;
    }

    private static string ToPlainText(string html)
    {
        var text = WebUtility.HtmlDecode(Regex.Replace(html, @"<[^>]+>", " ", RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2)));
        return Regex.Replace(text, @"\s+", " ").Trim();
    }
}
