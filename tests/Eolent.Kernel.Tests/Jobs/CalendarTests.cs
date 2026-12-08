using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Jobs;

namespace Eolent.Kernel.Tests.Jobs;

// The working days of the built-in calendars must be exactly those of the hub's pinned conformance data (conformance/data/holidays.json, copied as Jobs/holidays.json):
// a library update that changes a day fails here and is reviewed (spec/jobs.md section 6).
public sealed class CalendarTests
{
    public static TheoryData<string, int> PinnedYears()
    {
        var data = new TheoryData<string, int>();
        foreach (var calendar in Pinned().RootElement.GetProperty("calendars").EnumerateObject())
        {
            foreach (var year in calendar.Value.EnumerateObject())
            {
                data.Add(calendar.Name, int.Parse(year.Name, CultureInfo.InvariantCulture));
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PinnedYears))]
    public void The_working_days_are_those_of_the_conformance_data(string name, int year)
    {
        var holidays = Pinned().RootElement.GetProperty("calendars").GetProperty(name).GetProperty(year.ToString(CultureInfo.InvariantCulture))
            .EnumerateArray().Select(static h => DateOnly.Parse(h.GetProperty("date").GetString()!, CultureInfo.InvariantCulture)).ToHashSet();
        var calendar = WorkingDayCalendars.BuiltIn(name)!;

        var wrong = new List<string>();
        for (var day = new DateOnly(year, 1, 1); day.Year == year; day = day.AddDays(1))
        {
            var expected = day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !holidays.Contains(day);
            if (calendar.IsWorkingDay(day) != expected)
            {
                wrong.Add($"{day:yyyy-MM-dd} expected {(expected ? "working" : "not working")}");
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public void Every_calendar_of_the_contract_is_pinned()
    {
        var pinned = Pinned().RootElement.GetProperty("calendars").EnumerateObject().Select(static c => c.Name).ToHashSet();

        Assert.Equal(WorkingDayCalendars.BuiltInNames.Where(static n => n != WorkingDayCalendars.WorkingDays).Order(), pinned.Order());
    }

    [Fact]
    public void The_pinned_data_covers_the_current_and_the_next_year()
    {
        // spec/jobs.md section 6 pins the current and the next year; when this fails, copy the hub's extended conformance/data/holidays.json here.
        var year = DateTime.UtcNow.Year;
        foreach (var calendar in Pinned().RootElement.GetProperty("calendars").EnumerateObject())
        {
            Assert.True(calendar.Value.TryGetProperty(year.ToString(CultureInfo.InvariantCulture), out _), $"{calendar.Name} has no pinned holidays for {year}");
            Assert.True(calendar.Value.TryGetProperty((year + 1).ToString(CultureInfo.InvariantCulture), out _), $"{calendar.Name} has no pinned holidays for {year + 1}");
        }
    }

    [Fact]
    public void The_plain_calendar_is_monday_to_friday()
    {
        var calendar = WorkingDayCalendars.BuiltIn(WorkingDayCalendars.WorkingDays)!;

        Assert.True(calendar.IsWorkingDay(new DateOnly(2026, 12, 25)));
        Assert.False(calendar.IsWorkingDay(new DateOnly(2026, 12, 26)));
        Assert.False(calendar.IsWorkingDay(new DateOnly(2026, 12, 27)));
    }

    [Theory]
    [InlineData("workingDays", true, true)]
    [InlineData("workingDays:CZ", true, true)]
    [InlineData("workingDays:US", true, true)]
    [InlineData("workingDays:DE", true, false)]
    [InlineData("company", false, false)]
    public void Names_starting_with_working_days_are_reserved(string name, bool reserved, bool builtIn)
    {
        Assert.Equal(reserved, WorkingDayCalendars.IsReserved(name));
        Assert.Equal(builtIn, WorkingDayCalendars.IsBuiltIn(name));
        Assert.Equal(builtIn, WorkingDayCalendars.BuiltIn(name) is not null);
    }

    private static JsonDocument Pinned()
    {
        using var stream = typeof(CalendarTests).Assembly.GetManifestResourceStream("Conformance-holidays.json")!;
        using var reader = new StreamReader(stream);
        return JsonDocument.Parse(reader.ReadToEnd());
    }
}
