using System.Globalization;
using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>Parses and calculates next run times for recurring background tasks.</summary>
public static class RecurringScheduleCalculator
{
    public const int MinIntervalSeconds = 10;
    public const int MaxIntervalSeconds = 30 * 24 * 60 * 60; // 30 days

    public static bool TryParseSpec(
        string kindToken,
        string valueToken,
        out RecurringScheduleKind kind,
        out int? intervalSeconds,
        out string? dailyTime,
        out string? error)
    {
        kind = default;
        intervalSeconds = null;
        dailyTime = null;
        error = null;

        if (kindToken.Equals("every", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseDurationSeconds(valueToken, out var seconds, out error))
                return false;
            kind = RecurringScheduleKind.Interval;
            intervalSeconds = seconds;
            return true;
        }

        if (kindToken.Equals("daily", StringComparison.OrdinalIgnoreCase))
        {
            if (!TimeOnly.TryParseExact(valueToken, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                error = "Daily time must use 24-hour HH:mm format (for example, 09:00 or 21:30).";
                return false;
            }
            kind = RecurringScheduleKind.Daily;
            dailyTime = parsed.ToString("HH:mm", CultureInfo.InvariantCulture);
            return true;
        }

        error = "Schedule must start with 'every <duration>' (e.g. every 30m) or 'daily <HH:mm>' (e.g. daily 09:00).";
        return false;
    }

    public static bool TryParseDurationSeconds(string text, out int seconds, out string? error)
    {
        seconds = 0;
        error = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length < 2)
        {
            error = "Duration must look like 30s, 15m, 2h, or 1d.";
            return false;
        }

        var trimmed = text.Trim();
        var unit = char.ToLowerInvariant(trimmed[^1]);
        if (!int.TryParse(trimmed[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            error = "Duration amount must be a positive whole number (e.g. 30s, 15m, 2h, 1d).";
            return false;
        }

        long multiplier = unit switch
        {
            's' => 1,
            'm' => 60,
            'h' => 3_600,
            'd' => 86_400,
            _ => 0
        };
        if (multiplier == 0)
        {
            error = "Duration unit must be one of s (seconds), m (minutes), h (hours), or d (days).";
            return false;
        }

        var total = amount * multiplier;
        if (total < MinIntervalSeconds || total > MaxIntervalSeconds)
        {
            error = $"Duration must be between {MinIntervalSeconds} seconds and 30 days.";
            return false;
        }

        seconds = (int)total;
        return true;
    }

    public static DateTimeOffset ComputeNextRunAfter(
        RecurringScheduleKind kind,
        int? intervalSeconds,
        string? dailyTime,
        DateTimeOffset nowUtc,
        TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        var utcNow = nowUtc.ToUniversalTime();

        if (kind == RecurringScheduleKind.Interval)
        {
            if (intervalSeconds is null or < MinIntervalSeconds)
                throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
            return utcNow.AddSeconds(intervalSeconds.Value);
        }

        if (kind == RecurringScheduleKind.Daily)
        {
            if (string.IsNullOrWhiteSpace(dailyTime) ||
                !TimeOnly.TryParseExact(dailyTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetTime))
            {
                throw new ArgumentException("Daily schedule time must use HH:mm format.", nameof(dailyTime));
            }

            var localNow = TimeZoneInfo.ConvertTime(utcNow, timeZone);
            var candidateDate = DateOnly.FromDateTime(localNow.DateTime);
            for (var dayOffset = 0; dayOffset < 3; dayOffset++)
            {
                var candidateUtc = ResolveLocalDateTimeToUtc(candidateDate.AddDays(dayOffset), targetTime, timeZone);
                if (candidateUtc > utcNow)
                    return candidateUtc;
            }
            return utcNow.AddDays(1);
        }

        throw new ArgumentOutOfRangeException(nameof(kind));
    }

    public static DateTimeOffset ComputeNextRunAfter(
        RecurringTaskRecord schedule,
        DateTimeOffset nowUtc,
        TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(timeZone);
        if (schedule.ScheduleKind == RecurringScheduleKind.Interval)
        {
            if (schedule.IntervalSeconds is null or < MinIntervalSeconds)
                throw new ArgumentOutOfRangeException(nameof(schedule), "Interval must be at least 10 seconds.");

            // Advance from the schedule's existing anchor in whole intervals so polling jitter does not drift cadence.
            var utcNow = nowUtc.ToUniversalTime();
            var anchor = schedule.NextRunUtc.ToUniversalTime();
            if (anchor > utcNow)
                return anchor;
            var stepTicks = TimeSpan.FromSeconds(schedule.IntervalSeconds.Value).Ticks;
            var elapsedTicks = utcNow.Ticks - anchor.Ticks;
            var steps = (elapsedTicks / stepTicks) + 1;
            return anchor.AddTicks(steps * stepTicks);
        }

        return ComputeNextRunAfter(schedule.ScheduleKind, schedule.IntervalSeconds, schedule.DailyTime, nowUtc, timeZone);
    }

    public static string FormatSchedule(RecurringTaskRecord schedule) => schedule.ScheduleKind switch
    {
        RecurringScheduleKind.Interval => $"every {FormatDuration(schedule.IntervalSeconds ?? 0)}",
        RecurringScheduleKind.Daily => $"daily {schedule.DailyTime}",
        _ => schedule.ScheduleKind.ToString()
    };

    private static string FormatDuration(int seconds)
    {
        if (seconds % 86_400 == 0)
            return $"{seconds / 86_400}d";
        if (seconds % 3_600 == 0)
            return $"{seconds / 3_600}h";
        if (seconds % 60 == 0)
            return $"{seconds / 60}m";
        return $"{seconds}s";
    }

    private static DateTimeOffset ResolveLocalDateTimeToUtc(DateOnly date, TimeOnly time, TimeZoneInfo timeZone)
    {
        var unspecified = DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(unspecified))
        {
            // Advance past a DST spring-forward gap to the first valid local minute.
            for (var minute = 1; minute <= 180; minute++)
            {
                var shifted = unspecified.AddMinutes(minute);
                if (!timeZone.IsInvalidTime(shifted))
                {
                    unspecified = shifted;
                    break;
                }
            }
        }

        var offset = timeZone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset).ToUniversalTime();
    }
}
