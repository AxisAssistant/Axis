using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Web;

public static class SearchToolRegistration
{
    public static bool IsEnabled(string? enabledValue, string? endpointValue) =>
        bool.TryParse(enabledValue, out var enabled) ? enabled : !string.IsNullOrWhiteSpace(endpointValue);

    public static List<ITool> CreateTools(
        string? enabledValue,
        string? endpointValue,
        List<ITool>? tools = null,
        HttpClient? httpClient = null,
        NewsArticleUrlAllowlist? articleUrls = null,
        HttpClient? articleHttpClient = null)
    {
        tools ??= [];
        if (!IsEnabled(enabledValue, endpointValue))
            return tools;

        var endpoint = SearXngWebSearchProvider.ParseEndpoint(endpointValue);
        var client = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var provider = new SearXngWebSearchProvider(client, endpoint);
        var allowlist = articleUrls ?? NewsArticleUrlAllowlist.ProcessSession;
        tools.Add(new WebSearchTool(provider));
        tools.Add(new NewsSearchTool(provider, allowlist));
        tools.Add(new ReadNewsArticleTool(articleHttpClient ?? ReadNewsArticleTool.CreateSafeHttpClient(), allowlist));
        return tools;
    }
}
