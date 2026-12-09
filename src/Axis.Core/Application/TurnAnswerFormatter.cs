using System.Globalization;
using System.Text;
using System.Text.Json;
using Axis.Core.Infrastructure.Web;
using Axis.Core.Models;

namespace Axis.Core.Application;

/// <param name="UsesModelText">
/// True when the grounded answer also carries the model's own text (see <see cref="TurnAnswer.UsesModelText"/>).
/// </param>
public sealed record GroundedTurnAnswer(string? Display, string? History, bool IsGrounded, bool UsesModelText = false);

/// <summary>The fixed text for a turn's weather lookup: the forecast, or a notice that the lookup failed.</summary>
public sealed record WeatherTurnAnswer(string Text, bool Succeeded);

/// <summary>
/// Shared grounded-answer formatter used by both interactive chat and background tasks so small local models
/// cannot reword or fabricate weather forecasts or news headlines.
/// </summary>
public static class TurnAnswerFormatter
{
    private const string UnreadableForecast = "I couldn't read the weather forecast returned by the provider.";

    public static GroundedTurnAnswer Compose(
        string userText,
        IReadOnlyList<ConversationMessage> turnMessages,
        string modelDisplay,
        string modelHistory,
        DateTimeOffset nowUtc,
        bool stoppedByToolFailure = false)
    {
        var weatherAnswer = FormatWeatherAnswer(turnMessages);
        if (weatherAnswer is not null)
            return new GroundedTurnAnswer(weatherAnswer, weatherAnswer, IsGrounded: true);

        var newsAnswer = NewsTurnAnswer.Compose(
            userText,
            turnMessages,
            modelDisplay,
            modelHistory,
            nowUtc,
            stoppedByToolFailure);
        if (newsAnswer is not null)
            return new GroundedTurnAnswer(newsAnswer.Display, newsAnswer.History, IsGrounded: true, newsAnswer.UsesModelText);

        return new GroundedTurnAnswer(null, null, IsGrounded: false);
    }

    public static string? FormatWeatherAnswer(IReadOnlyList<ConversationMessage> messages) =>
        ComposeWeatherAnswer(messages)?.Text;

    /// <summary>
    /// Builds the answer for the turn's last weather lookup, or null when the turn had none. A lookup that failed
    /// or returned something unreadable yields a fixed notice, never null: returning null would let the model's
    /// own text stand in as the forecast.
    /// </summary>
    public static WeatherTurnAnswer? ComposeWeatherAnswer(IReadOnlyList<ConversationMessage> messages)
    {
        var weatherToolMessage = messages.LastOrDefault(message => message.Role == "tool" && message.ToolName == "weather_forecast");
        if (weatherToolMessage is null)
            return null;
        try
        {
            using var envelope = JsonDocument.Parse(weatherToolMessage.Content);
            var hasContent = envelope.RootElement.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String;
            if (!envelope.RootElement.TryGetProperty("succeeded", out var succeeded) || succeeded.ValueKind != JsonValueKind.True)
            {
                var detail = hasContent ? TaskNotificationFormatter.SanitizeSingleLine(content.GetString()) : string.Empty;
                return new(
                    detail.Length == 0 ? "I couldn't get the weather forecast." : $"I couldn't get the weather forecast: {detail}",
                    Succeeded: false);
            }
            if (!hasContent)
                return new(UnreadableForecast, Succeeded: false);
            using var forecast = JsonDocument.Parse(content.GetString()!);
            var item = forecast.RootElement;
            var location = item.GetProperty("Location").GetString() ?? "the requested location";
            var date = item.GetProperty("Date").GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var condition = item.GetProperty("Condition").GetString() ?? "conditions unavailable";
            var output = new StringBuilder($"Forecast for {location} on {date}: {condition}.");
            if (item.GetProperty("MinimumTemperatureCelsius").ValueKind == JsonValueKind.Number &&
                item.GetProperty("MaximumTemperatureCelsius").ValueKind == JsonValueKind.Number)
                output.Append($" Low {item.GetProperty("MinimumTemperatureCelsius").GetDouble():0.#}°C, high {item.GetProperty("MaximumTemperatureCelsius").GetDouble():0.#}°C.");
            if (item.GetProperty("MaximumPrecipitationProbabilityPercent").ValueKind == JsonValueKind.Number)
                output.Append($" Precipitation chance up to {item.GetProperty("MaximumPrecipitationProbabilityPercent").GetInt32()}%.");
            if (item.GetProperty("PrecipitationMillimeters").ValueKind == JsonValueKind.Number)
                output.Append($" Expected precipitation {item.GetProperty("PrecipitationMillimeters").GetDouble():0.#} mm.");
            if (item.GetProperty("MaximumWindSpeedKilometersPerHour").ValueKind == JsonValueKind.Number)
                output.Append($" Maximum wind {item.GetProperty("MaximumWindSpeedKilometersPerHour").GetDouble():0.#} km/h.");
            output.Append(" Source: Open-Meteo.");
            return new(output.ToString(), Succeeded: true);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Not JSON, or JSON that is not a forecast in the expected shape.
            return new(UnreadableForecast, Succeeded: false);
        }
    }
}
