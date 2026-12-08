using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using PublicHoliday;

namespace Eolent.Kernel.Jobs;

/// <summary>A working-day calendar (spec/jobs.md section 6): which days a scheduled occurrence may run on.</summary>
public interface IWorkingDayCalendar
{
    /// <summary>Whether <paramref name="day"/> is a working day.</summary>
    bool IsWorkingDay(DateOnly day);
}

/// <summary>The built-in calendars of spec/jobs.md section 6 and the rule for calendar names.</summary>
public static class WorkingDayCalendars
{
    /// <summary>Monday to Friday.</summary>
    public const string WorkingDays = "workingDays";

    /// <summary>Monday to Friday without the public holidays of Czechia.</summary>
    public const string Czechia = "workingDays:CZ";

    /// <summary>Monday to Friday without the United States federal holidays on their observed days.</summary>
    public const string UnitedStates = "workingDays:US";

    private static readonly Dictionary<string, IWorkingDayCalendar> BuiltIns = new(StringComparer.Ordinal)
    {
        [WorkingDays] = new WeekdayCalendar(),
        [Czechia] = new CountryCalendar(new CzechRepublicPublicHoliday()),
        [UnitedStates] = new CountryCalendar(new USAPublicHoliday()),
    };

    /// <summary>The names of the built-in calendars.</summary>
    public static IReadOnlyCollection<string> BuiltInNames { get; } = [.. BuiltIns.Keys];

    /// <summary>Whether <paramref name="name"/> is reserved for the built-in calendars (it starts with <c>workingDays</c>).</summary>
    public static bool IsReserved(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith(WorkingDays, StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="name"/> is a built-in calendar.</summary>
    public static bool IsBuiltIn(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return BuiltIns.ContainsKey(name);
    }

    /// <summary>The built-in calendar of that name, or null.</summary>
    public static IWorkingDayCalendar? BuiltIn(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return BuiltIns.GetValueOrDefault(name);
    }

    internal static bool IsWeekday(DateOnly date) => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private sealed class WeekdayCalendar : IWorkingDayCalendar
    {
        public bool IsWorkingDay(DateOnly date) => IsWeekday(date);
    }

    // Monday to Friday without a country's public holidays, from the holiday library (the one class that uses it). The holidays of a date are those of its year and of the years
    // next to it, because an observed day can fall into the year before (the United States observe New Year's Day 2028 on Friday 31 December 2027).
    private sealed class CountryCalendar(IPublicHolidays holidays) : IWorkingDayCalendar
    {
        private readonly ConcurrentDictionary<int, HashSet<DateOnly>> _years = new();

        public bool IsWorkingDay(DateOnly date) => IsWeekday(date) && !Of(date.Year).Contains(date);

        private HashSet<DateOnly> Of(int year) => _years.GetOrAdd(year, y =>
            [.. Enumerable.Range(y - 1, 3)
                .Where(static candidate => candidate is > 1 and < 9999)
                .SelectMany(candidate => holidays.PublicHolidays(candidate))
                .Select(DateOnly.FromDateTime)
                .Where(day => day.Year == y)]);
    }
}
