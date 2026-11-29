using System.Text.RegularExpressions;

namespace Axis.Core.Application;

/// <summary>Conservative, deterministic screening for external text transfers; not a complete privacy classifier.</summary>
public static partial class ExternalDataSensitivity
{
    private static readonly string[] PersonalMarkers =
    [
        "i", "im", "me", "my", "mine", "we", "our", "us"
    ];

    private static readonly string[] SensitiveTopics =
    [
        "health", "medical", "symptom", "diagnosis", "prescription", "medication", "medicine", "therapy",
        "bank", "salary", "income", "credit card", "account number", "tax return", "social security",
        "password", "api key", "secret", "passport", "home address", "phone number", "email address",
        "健康", "医療", "症状", "診断", "処方", "薬", "治療", "銀行", "給与", "年収", "口座", "税金",
        "マイナンバー", "パスワード", "住所", "電話番号", "メールアドレス", "生年月日", "保険証"
    ];

    public static bool RequiresConfirmation(string text)
    {
        var terms = Regex.Matches(text, @"[\p{L}\p{N}]+")
            .Select(match => match.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasPersonalMarker = PersonalMarkers.Any(terms.Contains) ||
            new[] { "私", "僕", "わたし", "自分", "うち", "私の", "僕の" }
                .Any(marker => text.Contains(marker, StringComparison.Ordinal));
        var hasSensitiveTopic = SensitiveTopics.Any(topic => text.Contains(topic, StringComparison.OrdinalIgnoreCase));
        return EmailPattern().IsMatch(text) || PaymentCardPattern().IsMatch(text) || PhonePattern().IsMatch(text) ||
            (hasPersonalMarker && hasSensitiveTopic) ||
            terms.Contains("password") || terms.Contains("secret") || terms.Contains("token") ||
            text.Contains("パスワード", StringComparison.Ordinal) || text.Contains("マイナンバー", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\b(?:\d[ -]*?){13,19}\b", RegexOptions.CultureInvariant)]
    private static partial Regex PaymentCardPattern();

    [GeneratedRegex(@"(?<!\w)(?:\+?\d{1,3}[ .-]?)?(?:\(\d{2,4}\)|\d{2,4})[ .-]?\d{3,4}[ .-]?\d{3,4}(?!\w)", RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();
}
