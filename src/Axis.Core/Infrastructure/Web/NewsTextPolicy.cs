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
        var withoutNoise = Regex.Replace(html, @"<!--[\s\S]*?-->", " ", RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        foreach (var tag in new[] { "script", "style", "nav", "footer", "header" })
            withoutNoise = Regex.Replace(withoutNoise, $@"<{tag}\b[^>]*>[\s\S]*?</{tag}\s*>", " ", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
        var text = WebUtility.HtmlDecode(Regex.Replace(withoutNoise, @"<[^>]+>", " ", RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2)));
        return Regex.Replace(text, @"\s+", " ").Trim() is { } normalized
            ? normalized[..Math.Min(normalized.Length, maxCharacters)]
            : string.Empty;
    }
}
