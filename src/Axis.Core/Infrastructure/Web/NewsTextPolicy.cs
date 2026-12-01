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

    public static string HtmlToText(string html, int maxCharacters = 12_000)
    {
        if (maxCharacters <= 0)
            return string.Empty;
        var withoutNoise = Regex.Replace(html, @"<!--[\s\S]*?-->", " ", RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        foreach (var tag in new[] { "script", "style", "nav", "footer", "header", "aside" })
            withoutNoise = Regex.Replace(withoutNoise, $@"<{tag}\b[^>]*>[\s\S]*?</{tag}\s*>", " ", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        var pageText = ToPlainText(withoutNoise);
        var referenceLength = Math.Min(pageText.Length, maxCharacters);
        // Prefer <main> before <article> so pages whose body sits in <main> with related <article> cards keep the body.
        // Track tag nesting, pick the longest candidate, and fall back to the full page if the extraction is tiny.
        foreach (var tag in new[] { "main", "article" })
        {
            var best = string.Empty;
            foreach (var inner in ExtractTopLevelElements(withoutNoise, tag))
            {
                var candidate = ToPlainText(inner);
                if (candidate.Length > best.Length)
                    best = candidate;
            }
            if (best.Length > 0 && best.Length * 5 >= referenceLength)
                return best[..Math.Min(best.Length, maxCharacters)];
        }
        return pageText[..Math.Min(pageText.Length, maxCharacters)];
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
