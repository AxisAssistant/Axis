using System.Net;
using System.Text.RegularExpressions;

namespace Axis.Core.Infrastructure.Web;

public static partial class NewsTextPolicy
{
    public static string ConciseHeadline(string title)
    {
        var cleaned = Regex.Replace(title, @"https?://\S+|www\.\S+", string.Empty, RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim(' ', '-', '—', '|', ':');
        return cleaned.Length <= 120 ? cleaned : cleaned[..117].TrimEnd() + "…";
    }

    public static string HtmlToText(string html, int maxCharacters = 12_000)
    {
        var withoutNoise = Regex.Replace(html, @"<(?:script|style|nav|footer|header)\b[^>]*>[\s\S]*?</(?:script|style|nav|footer|header)\s*>", " ", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
        var text = WebUtility.HtmlDecode(Regex.Replace(withoutNoise, @"<[^>]+>", " ", RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100)));
        return Regex.Replace(text, @"\s+", " ").Trim() is { } normalized
            ? normalized[..Math.Min(normalized.Length, maxCharacters)]
            : string.Empty;
    }
}
