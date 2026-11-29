using System.Globalization;
using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure.Weather;

/// <summary>Geocodes a place and fetches a local-time daily forecast from Open-Meteo.</summary>
public sealed class OpenMeteoWeatherProvider(HttpClient httpClient) : IWeatherForecastProvider
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public async Task<DailyWeatherForecast> GetDailyForecastAsync(
        string location, int daysAhead, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        if (location.Length > 160)
            throw new ArgumentException("Location must be at most 160 characters.", nameof(location));
        if (daysAhead is < 0 or > 15)
            throw new ArgumentOutOfRangeException(nameof(daysAhead));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var place = await GeocodeAsync(location, timeout.Token).ConfigureAwait(false);
        var query = string.Join('&',
            $"latitude={place.Latitude.ToString("R", CultureInfo.InvariantCulture)}",
            $"longitude={place.Longitude.ToString("R", CultureInfo.InvariantCulture)}",
            "daily=weather_code,temperature_2m_min,temperature_2m_max,precipitation_probability_max,precipitation_sum,wind_speed_10m_max",
            "forecast_days=16",
            "timezone=auto");
        using var forecastDocument = await GetJsonAsync(
            new Uri($"https://api.open-meteo.com/v1/forecast?{query}"), timeout.Token).ConfigureAwait(false);
        var daily = forecastDocument.RootElement.TryGetProperty("daily", out var dailyElement) && dailyElement.ValueKind == JsonValueKind.Object
            ? dailyElement
            : throw new WeatherProviderException("The weather provider returned no daily forecast.");

        var dateText = ReadStringAt(daily, "time", daysAhead);
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new WeatherProviderException("The weather provider returned an invalid forecast date.");

        return new DailyWeatherForecast(
            place.DisplayName,
            date,
            DescribeWeatherCode(ReadIntAt(daily, "weather_code", daysAhead)),
            ReadDoubleAt(daily, "temperature_2m_min", daysAhead),
            ReadDoubleAt(daily, "temperature_2m_max", daysAhead),
            ReadIntAt(daily, "precipitation_probability_max", daysAhead),
            ReadDoubleAt(daily, "precipitation_sum", daysAhead),
            ReadDoubleAt(daily, "wind_speed_10m_max", daysAhead));
    }

    private async Task<GeocodedPlace> GeocodeAsync(string location, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(location)}&count=5&language=en&format=json");
        using var document = await GetJsonAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            throw new WeatherProviderException($"No matching place was found for '{location}'. Try adding its region or country.");

        var match = results[0];
        if (!match.TryGetProperty("latitude", out var latitude) || !latitude.TryGetDouble(out var lat) ||
            !match.TryGetProperty("longitude", out var longitude) || !longitude.TryGetDouble(out var lon))
            throw new WeatherProviderException("The weather provider returned a place without coordinates.");

        var name = ReadOptionalString(match, "name") ?? location;
        var admin1 = ReadOptionalString(match, "admin1");
        var country = ReadOptionalString(match, "country");
        var displayName = string.Join(", ", new[] { name, admin1, country }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Distinct(StringComparer.OrdinalIgnoreCase));
        return new(lat, lon, displayName);
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new WeatherProviderException($"The weather provider returned HTTP {(int)response.StatusCode}.");
        return await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string DescribeWeatherCode(int? code) => code switch
    {
        0 => "Clear sky",
        1 => "Mainly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 => "Slight rain",
        63 => "Moderate rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 => "Slight snow",
        73 => "Moderate snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 or 81 or 82 => "Rain showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorm",
        96 or 99 => "Thunderstorm with hail",
        _ => "Unknown conditions"
    };

    private static string ReadStringAt(JsonElement parent, string property, int index) =>
        ReadArrayValue(parent, property, index) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()!
            : throw new WeatherProviderException($"The weather provider omitted '{property}'.");

    private static int? ReadIntAt(JsonElement parent, string property, int index)
    {
        var value = ReadArrayValue(parent, property, index);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : null;
    }

    private static double? ReadDoubleAt(JsonElement parent, string property, int index)
    {
        var value = ReadArrayValue(parent, property, index);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var result) ? result : null;
    }

    private static JsonElement ReadArrayValue(JsonElement parent, string property, int index)
    {
        if (!parent.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() <= index)
            throw new WeatherProviderException($"The weather provider omitted forecast field '{property}'.");
        return values[index];
    }

    private static string? ReadOptionalString(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record GeocodedPlace(double Latitude, double Longitude, string DisplayName);
}
