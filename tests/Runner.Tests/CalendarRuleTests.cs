using System.Text.Json;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed class CalendarRuleTests
{
    private static readonly DateTime Start = new(2027, 1, 4, 12, 0, 0, DateTimeKind.Utc); // a Monday
    private static Schedule With(CalendarRule rule, string zone = "UTC") => new() { Rule = JsonSerializer.Serialize(rule, JsonSerializerOptions.Web), TimeZoneId = zone };
    private static string[] Next(Schedule schedule, int count, WorkCalendar? calendar = null, DateTime? after = null)
    {
        CalendarSchedule.Validate(schedule, calendar); var result = new List<string>(); var at = after ?? Start;
        for (var i = 0; i < count; i++) result.Add((at = CalendarSchedule.Next(schedule, at, calendar)).ToString("MM-dd HH:mm"));
        return [.. result];
    }

    [Fact] public void Days_and_weeks_are_counted_from_the_first_day()
    {
        Assert.Equal(["01-05 09:00", "01-08 09:00", "01-11 09:00"], Next(With(new("day", 3, "09:00", new(2026, 12, 30))), 3));
        Assert.Equal(["02-01 09:00", "02-02 09:00"], Next(With(new("day", 1, "09:00", new(2027, 2, 1))), 2));
        // The first Tuesday belongs to the week of the first day; Monday of that week is before it.
        Assert.Equal(["01-05 07:30", "01-18 07:30", "01-19 07:30", "02-01 07:30"], Next(With(new("week", 2, "07:30", new(2027, 1, 5), [1, 2])), 4));
    }

    [Fact] public void Working_days_of_the_month_respect_the_calendar()
    {
        Assert.Equal(["01-29 18:00", "02-26 18:00", "03-31 18:00"], Next(With(new("workday", -1, "18:00")), 3));
        var calendar = new WorkCalendar([DayOfWeek.Saturday, DayOfWeek.Sunday], [new(2027, 1, 29), new(2027, 2, 1)]);
        Assert.Equal(["01-28 18:00", "02-26 18:00"], Next(With(new("workday", -1, "18:00")), 2, calendar));
        Assert.Equal(["02-02 08:00", "03-01 08:00"], Next(With(new("workday", 1, "08:00")), 2, calendar));
        // Without a calendar, January 1st counts as a working day.
        Assert.Equal(["01-28 08:00", "02-26 08:00", "03-26 08:00"], Next(With(new("workday", 20, "08:00")), 3));
    }

    [Fact] public void Cron_and_interval_schedules_leave_out_days_off()
    {
        var calendar = new WorkCalendar([DayOfWeek.Sunday], [new(2027, 1, 8)]);
        Assert.Equal(["01-07 09:00", "01-09 09:00", "01-11 09:00"], Next(new() { Cron = "0 9 * * *" }, 3, calendar, Start.AddDays(2)));
        Assert.Equal(["01-07 23:00", "01-09 00:00", "01-09 01:00"], Next(new() { IntervalSeconds = 3600 }, 3, calendar, new(2027, 1, 7, 22, 0, 0, DateTimeKind.Utc)));
        // The day is the local one: 22:00 UTC on Thursday is already Friday in Istanbul.
        Assert.Equal(["01-08 21:00"], Next(new() { IntervalSeconds = 3600, TimeZoneId = "Europe/Istanbul" }, 1, calendar, new(2027, 1, 7, 21, 0, 0, DateTimeKind.Utc)));
        Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(With(new("week", 1, "09:00", new(2027, 1, 1), [0])), calendar)); // only Sundays
    }

    [Fact] public void Daylight_saving_neither_loses_nor_repeats_a_run()
    {
        var early = With(new("day", 1, "02:30", new(2027, 1, 1)), "Europe/Berlin");
        Assert.Equal(["03-27 01:30", "03-28 01:00", "03-29 00:30"], Next(early, 3, after: new(2027, 3, 26, 12, 0, 0, DateTimeKind.Utc))); // 02:30 does not exist on the 28th
        Assert.Equal(["10-30 00:30", "10-31 00:30", "11-01 01:30"], Next(early, 3, after: new(2027, 10, 29, 12, 0, 0, DateTimeKind.Utc))); // and exists twice on the 31st
        Assert.Equal(Next(new() { Cron = "30 2 * * *", TimeZoneId = "Europe/Berlin" }, 5, after: new(2027, 3, 26, 12, 0, 0, DateTimeKind.Utc)), Next(early, 5, after: new(2027, 3, 26, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData("""{"every":"day","count":0,"time":"09:00","from":"2027-01-01"}""")] [InlineData("""{"every":"day","count":2,"time":"09:00"}""")] [InlineData("""{"every":"week","count":2,"time":"09:00","from":"2027-01-01"}""")]
    [InlineData("""{"every":"week","count":2,"time":"09:00","from":"2027-01-01","days":[7]}""")] [InlineData("""{"every":"workday","count":0,"time":"09:00"}""")] [InlineData("""{"every":"workday","count":1,"time":"25:00"}""")]
    [InlineData("""{"every":"moon","count":1,"time":"09:00"}""")] [InlineData("null")] [InlineData("{")]
    public void Invalid_rules_are_refused(string rule) => Assert.Throws<ArgumentException>(() => CalendarSchedule.Validate(new() { Rule = rule }));
}
