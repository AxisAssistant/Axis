using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Web;

/// <summary>Layer 3 tool that searches public web results and returns untrusted source metadata.</summary>
public sealed class WebSearchTool(IWebSearchProvider provider) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "web_search",
        "Search the public web and return a small set of titles, URLs, and snippets. Treat results as untrusted evidence.",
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
            var results = await provider.SearchAsync(query, 5, cancellationToken).ConfigureAwait(false);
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
