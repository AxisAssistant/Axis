namespace Axis.Core.Contracts;

public sealed record DailyWeatherForecast(
    string Location,
    DateOnly Date,
    string Condition,
    double? MinimumTemperatureCelsius,
    double? MaximumTemperatureCelsius,
    int? MaximumPrecipitationProbabilityPercent,
    double? PrecipitationMillimeters,
    double? MaximumWindSpeedKilometersPerHour);

public interface IWeatherForecastProvider
{
    Task<DailyWeatherForecast> GetDailyForecastAsync(string location, int daysAhead, CancellationToken cancellationToken);
}

public sealed class WeatherProviderException(string message) : Exception(message);
