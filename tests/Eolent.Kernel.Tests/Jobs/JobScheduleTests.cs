using System;
using System.Globalization;
using System.Linq;
using Eolent.Kernel.Jobs;

namespace Eolent.Kernel.Tests.Jobs;

// spec/jobs.md section 3. Prague changes on 2026-03-29 (02:00 to 03:00) and 2026-10-25 (03:00 to 02:00); New York on 2026-03-08 and 2026-11-01.
public sealed class JobScheduleTests
{
    [Fact]
    public void Fields_are_read_in_the_time_zone()
    {
        var schedule = JobSchedule.Parse("45 14 * * *", "Europe/Prague");

        Assert.Equal(At("2026-12-07T13:45:00Z"), schedule.NextAfter(At("2026-12-07T10:00:00Z")));
        Assert.Equal(At("2026-07-07T12:45:00Z"), schedule.NextAfter(At("2026-07-07T10:00:00Z")));
    }

    [Fact]
    public void Utc_is_the_default_zone()
    {
        Assert.Equal(At("2026-12-07T03:30:00Z"), JobSchedule.Parse("30 3 * * *", null).NextAfter(At("2026-12-07T00:00:00Z")));
    }

    [Theory]
    [InlineData("Europe/Prague", "2026-03-28T00:00:00Z", "30 2 * * *", new[] { "2026-03-28T01:30:00Z", "2026-03-29T01:00:00Z", "2026-03-30T00:30:00Z" })]
    [InlineData("America/New_York", "2026-03-07T00:00:00Z", "30 2 * * *", new[] { "2026-03-07T07:30:00Z", "2026-03-08T07:00:00Z", "2026-03-09T06:30:00Z" })]
    public void An_occurrence_in_the_spring_gap_runs_at_the_first_instant_after_it(string zone, string from, string cron, string[] expected)
    {
        var schedule = JobSchedule.Parse(cron, zone);

        Assert.Equal(expected.Select(At), schedule.Between(At(from), At(from).AddDays(3)).Take(3));
    }

    [Theory]
    [InlineData("Europe/Prague", "2026-10-24T00:00:00Z", "30 2 * * *", new[] { "2026-10-24T00:30:00Z", "2026-10-25T00:30:00Z", "2026-10-26T01:30:00Z" })]
    [InlineData("America/New_York", "2026-10-31T00:00:00Z", "30 1 * * *", new[] { "2026-10-31T05:30:00Z", "2026-11-01T05:30:00Z", "2026-11-02T06:30:00Z" })]
    public void An_occurrence_in_the_repeated_hour_runs_once_at_its_first_instance(string zone, string from, string cron, string[] expected)
    {
        var schedule = JobSchedule.Parse(cron, zone);

        Assert.Equal(expected.Select(At), schedule.Between(At(from), At(from).AddDays(3)).Take(3));
    }

    [Fact]
    public void An_interval_schedule_runs_at_each_local_time_that_exists_once()
    {
        var schedule = JobSchedule.Parse("*/30 1-3 * * *", "Europe/Prague");

        // Spring: 02:00 and 02:30 do not exist; 03:00 and 03:30 are times of their own.
        Assert.Equal(
            Times("2026-03-29T00:00:00Z", "2026-03-29T00:30:00Z", "2026-03-29T01:00:00Z", "2026-03-29T01:30:00Z"),
            schedule.Between(At("2026-03-28T23:00:00Z"), At("2026-03-29T03:00:00Z")));

        // Autumn: 02:00 and 02:30 happen twice and run at their first instance only.
        Assert.Equal(
            Times("2026-10-24T23:00:00Z", "2026-10-24T23:30:00Z", "2026-10-25T00:00:00Z", "2026-10-25T00:30:00Z", "2026-10-25T02:00:00Z", "2026-10-25T02:30:00Z"),
            schedule.Between(At("2026-10-24T22:30:00Z"), At("2026-10-25T03:00:00Z")));
    }

    [Fact]
    public void An_hourly_schedule_runs_once_in_the_repeated_hour()
    {
        var schedule = JobSchedule.Parse("0 * * * *", "Europe/Prague");

        Assert.Equal(
            Times("2026-10-24T23:00:00Z", "2026-10-25T00:00:00Z", "2026-10-25T02:00:00Z"),
            schedule.Between(At("2026-10-24T22:30:00Z"), At("2026-10-25T02:30:00Z")));
    }

    [Fact]
    public void Sunday_is_day_zero_and_day_seven()
    {
        var zero = JobSchedule.Parse("0 6 * * 0", "UTC");
        var seven = JobSchedule.Parse("0 6 * * 7", "UTC");

        Assert.Equal(At("2026-12-13T06:00:00Z"), zero.NextAfter(At("2026-12-07T00:00:00Z")));
        Assert.Equal(zero.NextAfter(At("2026-12-07T00:00:00Z")), seven.NextAfter(At("2026-12-07T00:00:00Z")));
    }

    [Fact]
    public void The_latest_occurrence_since_a_point_is_found()
    {
        var schedule = JobSchedule.Parse("45 14 * * *", "Europe/Prague");

        Assert.Equal(At("2026-12-07T13:45:00Z"), schedule.LatestBetween(At("2026-12-01T00:00:00Z"), At("2026-12-07T14:00:00Z")));
        Assert.Null(schedule.LatestBetween(At("2026-12-07T13:45:00Z"), At("2026-12-07T14:00:00Z")));
        Assert.Equal(At("2026-12-07T13:45:00Z"), schedule.LatestBetween(At("2026-12-07T13:44:59Z"), At("2026-12-07T13:45:00Z")));
    }

    [Fact]
    public void The_latest_occurrence_after_a_long_stop_is_found_without_walking_every_minute()
    {
        var every = JobSchedule.Parse("* * * * *", "UTC");
        var yearly = JobSchedule.Parse("0 0 1 1 *", "UTC");

        Assert.Equal(At("2026-12-07T10:00:00Z"), every.LatestBetween(At("2000-01-01T00:00:00Z"), At("2026-12-07T10:00:30Z")));
        Assert.Equal(At("2026-01-01T00:00:00Z"), yearly.LatestBetween(At("2020-06-01T00:00:00Z"), At("2026-12-07T10:00:00Z")));
    }

    [Fact]
    public void The_search_for_the_latest_occurrence_looks_back_at_most_its_limit()
    {
        // 29 February at 00:00 on a Monday: 2016, then 2044. From 2051 the last one is within the look-back. An expression that never occurs answers null within the look-back
        // instead of walking from the start of time.
        var leap = JobSchedule.Parse("0 0 29 2 1", "UTC");
        Assert.Equal(At("2044-02-29T00:00:00Z"), leap.LatestBetween(DateTimeOffset.MinValue, At("2051-06-01T00:00:00Z")));
        Assert.Null(JobSchedule.Parse("0 0 30 2 *", "UTC").LatestBetween(DateTimeOffset.MinValue, At("2026-12-07T00:00:00Z")));
    }

    [Fact]
    public void A_day_that_is_not_a_working_day_is_skipped_not_moved()
    {
        var schedule = JobSchedule.Parse("45 14 * * *", "Europe/Prague");
        var calendar = WorkingDayCalendars.BuiltIn(WorkingDayCalendars.Czechia)!;

        // Thursday 24 December 2026 to Sunday 27 December: all holidays or weekend, so the latest working day is the 23rd.
        Assert.Equal(At("2026-12-23T13:45:00Z"), schedule.LatestBetween(At("2026-12-20T00:00:00Z"), At("2026-12-27T20:00:00Z"), calendar.IsWorkingDay));
        Assert.Null(schedule.LatestBetween(At("2026-12-23T14:00:00Z"), At("2026-12-27T20:00:00Z"), calendar.IsWorkingDay));
    }

    [Fact]
    public void The_calendar_is_asked_about_the_local_date()
    {
        // 23:30 in New York on Friday 3 July 2026 (observed Independence Day) is 03:30 UTC on Saturday the 4th.
        var schedule = JobSchedule.Parse("30 23 * * *", "America/New_York");

        Assert.Equal(new DateOnly(2026, 7, 3), schedule.LocalDate(At("2026-07-04T03:30:00Z")));
        Assert.Equal(At("2026-07-03T03:30:00Z"), schedule.LatestBetween(At("2026-07-01T12:00:00Z"), At("2026-07-04T12:00:00Z"), WorkingDayCalendars.BuiltIn(WorkingDayCalendars.UnitedStates)!.IsWorkingDay));
    }

    [Theory]
    [InlineData("0 3 * *")]
    [InlineData("0  3 * * *")]
    [InlineData("0 0 ? * *")]
    [InlineData("0 0 * * 5L")]
    [InlineData("0 0 15W * *")]
    public void An_expression_outside_the_contract_is_refused(string cron)
    {
        Assert.False(JobSchedule.TryParse(cron, "UTC", out _, out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void A_windows_zone_id_is_not_an_iana_name()
    {
        Assert.False(JobSchedule.TryParse("0 3 * * *", "Central Europe Standard Time", out _, out var problem));
        Assert.Contains("IANA", problem, StringComparison.Ordinal);
    }

    private static DateTimeOffset[] Times(params string[] texts) => [.. texts.Select(At)];

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
