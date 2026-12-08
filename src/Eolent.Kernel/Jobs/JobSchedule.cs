using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Cronos;

namespace Eolent.Kernel.Jobs;

/// <summary>
/// The schedule of a job (spec/jobs.md section 3): a five-field cron expression read in an IANA time zone. It is the one class that uses the cron library, so no type of
/// the library is part of Eolent's API.
/// </summary>
/// <remarks>
/// The daylight-saving rule of the specification: an occurrence at a local time that does not exist (the clocks move forward) runs at the first instant after the gap,
/// and an occurrence at a local time that happens twice (the clocks move back) runs once, at its first instance. The library gives the first and runs an interval
/// expression (<c>*/30 * * * *</c>) in both instances of the repeated hour, so the second instance is filtered out here.
/// </remarks>
public sealed partial class JobSchedule
{
    private readonly CronExpression _expression;

    private JobSchedule(string cron, CronExpression expression, TimeZoneInfo timeZone)
    {
        Cron = cron;
        _expression = expression;
        TimeZone = timeZone;
    }

    /// <summary>The cron expression as written.</summary>
    public string Cron { get; }

    /// <summary>The time zone the fields are read in.</summary>
    public TimeZoneInfo TimeZone { get; }

    /// <summary>Reads a schedule; throws <see cref="FormatException"/> with the reason when it cannot.</summary>
    public static JobSchedule Parse(string cron, string? timeZone = "UTC") =>
        TryParse(cron, timeZone, out var schedule, out var problem) ? schedule! : throw new FormatException(problem);

    /// <summary>Reads a schedule. Only the contract's syntax is accepted: five fields of numbers, three-letter names, <c>*</c>, lists, ranges and steps; no seconds and no <c>L</c>, <c>W</c>, <c>#</c> or <c>?</c>.</summary>
    public static bool TryParse(string cron, string? timeZone, out JobSchedule? schedule, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(cron);
        schedule = null;
        var fields = cron.Split(' ', StringSplitOptions.None);
        if (fields.Length != 5)
        {
            problem = $"cron \"{cron}\" must have five fields separated by single spaces (minute, hour, day of month, month, day of week)";
            return false;
        }

        foreach (var field in fields)
        {
            if (!Field().IsMatch(field))
            {
                problem = $"cron \"{cron}\" has the field \"{field}\", which is not part of the contract (numbers, three-letter names, *, lists, ranges and steps only)";
                return false;
            }
        }

        CronExpression expression;
        try
        {
            expression = CronExpression.Parse(cron, CronFormat.Standard);
        }
        catch (CronFormatException exception)
        {
            problem = $"cron \"{cron}\" cannot be read: {exception.Message}";
            return false;
        }

        var zoneName = string.IsNullOrEmpty(timeZone) ? "UTC" : timeZone;
        if (!TryFindZone(zoneName, out var zone))
        {
            problem = $"time zone \"{zoneName}\" is not a known IANA time zone name";
            return false;
        }

        schedule = new JobSchedule(cron, expression, zone);
        problem = null;
        return true;
    }

    /// <summary>The first occurrence strictly after <paramref name="instant"/>, or null when there is none.</summary>
    public DateTimeOffset? NextAfter(DateTimeOffset instant)
    {
        var from = instant.UtcDateTime;
        while (true)
        {
            var next = _expression.GetNextOccurrence(from, TimeZone, inclusive: false);
            if (next is not { } found)
            {
                return null;
            }

            if (!IsSecondInstance(found))
            {
                return new DateTimeOffset(found, TimeSpan.Zero);
            }

            from = found;
        }
    }

    /// <summary>The occurrences in (<paramref name="after"/>, <paramref name="upTo"/>], in order.</summary>
    public IEnumerable<DateTimeOffset> Between(DateTimeOffset after, DateTimeOffset upTo)
    {
        for (var next = NextAfter(after); next is { } found && found <= upTo; next = NextAfter(found))
        {
            yield return found;
        }
    }

    /// <summary>
    /// The latest occurrence in (<paramref name="after"/>, <paramref name="upTo"/>] whose local date is a working day of <paramref name="calendar"/> (every day when it is null), or null.
    /// An occurrence on another day is skipped, not moved (spec/jobs.md section 3).
    /// </summary>
    /// <remarks>
    /// The search looks back at most <see cref="MaxLookBack"/> from <paramref name="upTo"/>: null also means that no such occurrence falls within it, even when one falls earlier. The scheduler
    /// asks only about occurrences since the job became known to its target (missed runs count from then), so a gap that long cannot hide a missed run of a job that runs at all; it only
    /// bounds the work for an expression that never or almost never occurs (for example 30 February).
    /// </remarks>
    public DateTimeOffset? LatestBetween(DateTimeOffset after, DateTimeOffset upTo, Func<DateOnly, bool>? calendar = null)
    {
        if (upTo <= after)
        {
            return null;
        }

        // Look back in growing windows, so a job every minute after a long stop does not walk every minute since it, and a yearly job is still found. Nothing older than the
        // last window (about 33 years) is looked at.
        foreach (var window in Windows)
        {
            var start = upTo - after <= window ? after : upTo - window;
            DateTimeOffset? latest = null;
            foreach (var occurrence in Between(start, upTo))
            {
                if (calendar is null || calendar(LocalDate(occurrence)))
                {
                    latest = occurrence;
                }
            }

            if (latest is not null || start == after)
            {
                return latest;
            }
        }

        return null;
    }

    /// <summary>The date of <paramref name="instant"/> in the schedule's time zone, the day a calendar is asked about.</summary>
    public DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, TimeZone).DateTime);

    /// <summary>How far back <see cref="LatestBetween"/> looks: 12000 days, about 33 years.</summary>
    public static readonly TimeSpan MaxLookBack = TimeSpan.FromDays(12000);

    private static readonly TimeSpan[] Windows = [TimeSpan.FromHours(2), TimeSpan.FromDays(2), TimeSpan.FromDays(40), TimeSpan.FromDays(400), TimeSpan.FromDays(3000), MaxLookBack];

    // The second instance of a repeated local time: its local time is ambiguous and the instant is not the earliest one that shows that local time.
    private bool IsSecondInstance(DateTime utc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZone);
        if (!TimeZone.IsAmbiguousTime(local))
        {
            return false;
        }

        var largest = TimeSpan.MinValue;
        foreach (var offset in TimeZone.GetAmbiguousTimeOffsets(local))
        {
            if (offset > largest)
            {
                largest = offset;
            }
        }

        var first = DateTime.SpecifyKind(local - largest, DateTimeKind.Utc);
        return utc != first;
    }

    private static bool TryFindZone(string name, out TimeZoneInfo zone)
    {
        if (name is "UTC" or "Etc/UTC")
        {
            zone = TimeZoneInfo.Utc;
            return true;
        }

        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.Utc;
            return false;
        }

        // A Windows zone id is not an IANA name, even on Windows where it would be found.
        return zone.HasIanaId || TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out _);
    }

    [GeneratedRegex(@"^(\*|\d+|[A-Za-z]{3})(-(\d+|[A-Za-z]{3}))?(/\d+)?(,(\*|\d+|[A-Za-z]{3})(-(\d+|[A-Za-z]{3}))?(/\d+)?)*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Field();
}
