using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Web;

/// <summary>Searches news published in the last day through the configured news provider.</summary>
public sealed class NewsSearchTool(INewsSearchProvider provider, NewsArticleUrlAllowlist? articleUrls = null) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "news_search",
        "Search recent news. Optional within_hours (1-8760) limits age; optional general_news=true filters gossip. Defaults: 24 hours, general_news=false. Returns article titles, URLs, and snippets.",
        new ToolInputSchema(
            new Dictionary<string, ToolValueType> { ["query"] = ToolValueType.String, ["within_hours"] = ToolValueType.Number, ["general_news"] = ToolValueType.Boolean },
            new HashSet<string>(["query"], StringComparer.Ordinal)),
        ToolRisk.ReadOnly,
        new HashSet<string>(["query"], StringComparer.Ordinal));

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var query = arguments.GetProperty("query").GetString();
        if (string.IsNullOrWhiteSpace(query))
            return ToolResult.Failure("invalid_query", "Search query cannot be empty.", stopTurn: true);
        try
        {
            // Keep bilingual searches within the small local model's prompt budget.
            var hours = arguments.TryGetProperty("within_hours", out var hoursValue) && hoursValue.ValueKind == JsonValueKind.Number ? hoursValue.GetDouble() : 24;
            if (hours is < 1 or > 8760 || double.IsNaN(hours) || double.IsInfinity(hours))
                return ToolResult.Failure("invalid_time_window", "within_hours must be between 1 and 8760.", stopTurn: true);
            var generalNews = arguments.TryGetProperty("general_news", out var generalValue) && generalValue.ValueKind == JsonValueKind.True;
            var results = await provider.SearchNewsAsync(query, 2, TimeSpan.FromHours(hours), generalNews, cancellationToken).ConfigureAwait(false);
            foreach (var result in results) (articleUrls ?? NewsArticleUrlAllowlist.ProcessSession).Add(result.Url);
            return ToolResult.Success(JsonSerializer.Serialize(results.Select(result => result with { Title = NewsTextPolicy.ConciseHeadline(result.Title) })));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException)
        {
            return ToolResult.Failure("invalid_query", "Search query exceeds provider limits.", stopTurn: true);
        }
        catch (SearchProviderException exception)
        {
            return ToolResult.Failure("search_provider_error", exception.Message, stopTurn: true);
        }
        catch (JsonException)
        {
            return ToolResult.Failure("search_provider_error", "Local SearXNG returned an invalid JSON response.", stopTurn: true);
        }
        catch (HttpRequestException)
        {
            return ToolResult.Failure("search_provider_unavailable", "Local SearXNG could not be reached. Start it with run-axis.ps1 or searxng/start.ps1.", stopTurn: true);
        }
    }
}
