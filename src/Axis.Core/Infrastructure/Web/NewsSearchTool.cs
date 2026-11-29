using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Web;

/// <summary>Searches news published in the last day through the configured news provider.</summary>
public sealed class NewsSearchTool(INewsSearchProvider provider) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "news_search",
        "Search recent news from the last 24 hours. Use for current events and questions about today's news; return article titles, URLs, and snippets.",
        new ToolInputSchema(
            new Dictionary<string, ToolValueType> { ["query"] = ToolValueType.String },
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
            var results = await provider.SearchNewsAsync(query, 2, cancellationToken).ConfigureAwait(false);
            return ToolResult.Success(JsonSerializer.Serialize(results));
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
