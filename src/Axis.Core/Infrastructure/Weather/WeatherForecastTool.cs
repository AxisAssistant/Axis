using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Weather;

/// <summary>Fetches a daily forecast for a named location from the configured weather provider.</summary>
public sealed class WeatherForecastTool(IWeatherForecastProvider provider) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "weather_forecast",
        "Get a daily weather forecast for a place. Use this for weather and forecast questions, never news_search. Set days_ahead to 0 for today, 1 for tomorrow, and so on (maximum 15).",
        new ToolInputSchema(
            new Dictionary<string, ToolValueType>
            {
                ["location"] = ToolValueType.String,
                ["days_ahead"] = ToolValueType.Integer
            },
            new HashSet<string>(["location"], StringComparer.Ordinal)),
        ToolRisk.ReadOnly,
        new HashSet<string>(["location"], StringComparer.Ordinal));

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var location = arguments.GetProperty("location").GetString();
        if (string.IsNullOrWhiteSpace(location))
            return ToolResult.Failure("invalid_location", "Weather location cannot be empty.", stopTurn: true);
        var daysAhead = arguments.TryGetProperty("days_ahead", out var dayValue) && dayValue.TryGetInt32(out var parsedDays)
            ? parsedDays
            : 0;
        if (daysAhead is < 0 or > 15)
            return ToolResult.Failure("invalid_forecast_day", "days_ahead must be between 0 and 15.", stopTurn: true);

        try
        {
            var forecast = await provider.GetDailyForecastAsync(location, daysAhead, cancellationToken).ConfigureAwait(false);
            return ToolResult.Success(JsonSerializer.Serialize(forecast));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException)
        {
            return ToolResult.Failure("invalid_location", "The requested location is invalid.", stopTurn: true);
        }
        catch (WeatherProviderException exception)
        {
            return ToolResult.Failure("weather_provider_error", exception.Message, stopTurn: true);
        }
        catch (HttpRequestException)
        {
            return ToolResult.Failure("weather_provider_unavailable", "The weather provider could not be reached.", stopTurn: true);
        }
        catch (JsonException)
        {
            return ToolResult.Failure("weather_provider_error", "The weather provider returned invalid JSON.", stopTurn: true);
        }
    }
}
