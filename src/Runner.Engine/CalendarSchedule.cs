using System.Globalization;
using System.Text.Json;
using Cronos;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>
/// A timetable that five-field cron cannot express, stored as JSON in <see cref="Schedule.Rule"/>:
/// every <paramref name="Count"/> days or weeks counted from <paramref name="From"/>, or the n-th working day of each month
/// (negative counts from the end: -1 is the last one).
/// </summary>
/// <param name="Every"><c>day</c>, <c>week</c> or <c>workday</c>.</param>
/// <param name="Time">Local time as <c>HH:mm</c>.</param>
/// <param name="Days">Days of the week for <c>week</c>; 0 is Sunday. A week starts on Monday.</param>
public sealed record CalendarRule(string Every, int Count, string Time, DateOnly? From = null, int[]? Days = null)
{
    public static CalendarRule Parse(string json)
    {
        try { return JsonSerializer.Deserialize<CalendarRule>(json, JsonSerializerOptions.Web) ?? throw new ArgumentException("Invalid calendar rule"); }
        catch (JsonException) { throw new ArgumentException("Invalid calendar rule"); }
    }

    internal TimeOnly At => TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : throw new ArgumentException("Invalid time in calendar rule");

    internal void Validate()
    {
        _ = At;
        var valid = Every switch
        {
            "day" => Count is >= 1 and <= 366 && From is not null && Days is null,
            "week" => Count is >= 1 and <= 52 && From is not null && Days is { Length: >= 1 and <= 7 } && Days.All(x => x is >= 0 and <= 6),
            "workday" => Count is (>= 1 and <= 20) or (>= -10 and <= -1) && From is null && Days is null,
            _ => false
        };
        if (!valid) throw new ArgumentException("Invalid calendar rule");
    }

    internal bool Matches(DateOnly date, WorkCalendar calendar) => Every switch
    {
        "day" => date >= From && (date.DayNumber - From!.Value.DayNumber) % Count == 0,
        // DayNumber 0 is a Monday, so dividing by 7 numbers the weeks.
        "week" => date >= From && Days!.Contains((int)date.DayOfWeek) && (date.DayNumber / 7 - From!.Value.DayNumber / 7) % Count == 0,
        _ => calendar.Works(date) && Enumerable.Range(1, DateTime.DaysInMonth(date.Year, date.Month)).Select(day => new DateOnly(date.Year, date.Month, day)).Where(calendar.Works).ToList() is var days &&
            Math.Abs(Count) <= days.Count && days[Count > 0 ? Count - 1 : days.Count + Count] == date
    };
}

/// <summary>Days on which schedules that use a calendar run: every day except the weekly days off and the listed dates.</summary>
public sealed class WorkCalendar(IEnumerable<DayOfWeek> daysOff, IEnumerable<DateOnly> holidays)
{
    public static readonly WorkCalendar Weekdays = new([DayOfWeek.Saturday, DayOfWeek.Sunday], []);
    private readonly HashSet<DayOfWeek> off = [.. daysOff];
    private readonly HashSet<DateOnly> dates = [.. holidays];
    public bool Works(DateOnly date) => !off.Contains(date.DayOfWeek) && !dates.Contains(date);

    public static WorkCalendar From(HolidayCalendar record) => new(
        JsonSerializer.Deserialize<int[]>(record.DaysOffJson)!.Select(x => (DayOfWeek)x), JsonSerializer.Deserialize<Dictionary<DateOnly, string>>(record.DatesJson)!.Keys);

    public static async Task<WorkCalendar?> LoadAsync(RunnerDb db, string? name, CancellationToken ct) => name is null ? null
        : await db.HolidayCalendars.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct) is { } record ? From(record) : throw new ArgumentException("Unknown holiday calendar");
}

public static class CalendarSchedule
{
    private const int MaxDays = 3660;

    /// <param name="calendar">The schedule's <see cref="Schedule.HolidayCalendar"/>; occurrences on its days off are left out.</param>
    public static DateTime Next(Schedule schedule, DateTime after, WorkCalendar? calendar = null)
    {
        if (schedule.Cron is null && schedule.Rule is null && calendar is null) return after.AddSeconds(schedule.IntervalSeconds);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        after = DateTime.SpecifyKind(after, DateTimeKind.Utc);
        if (schedule.Rule is { } json)
        {
            var rule = CalendarRule.Parse(json); var date = LocalDate(after, zone);
            if (rule.From > date) date = rule.From.Value;
            for (var i = 0; i < MaxDays; i++, date = date.AddDays(1))
                if (rule.Matches(date, calendar ?? WorkCalendar.Weekdays) && (calendar?.Works(date) ?? true) && ToUtc(date, rule.At, zone) is var due && due > after) return due;
            throw new ArgumentException("The rule has no future occurrence");
        }
        var cron = schedule.Cron is null ? null : CronExpression.Parse(schedule.Cron, CronFormat.Standard);
        for (var next = after.AddSeconds(schedule.IntervalSeconds); ;)
        {
            if (cron is not null) next = cron.GetNextOccurrence(after, zone) ?? throw new ArgumentException("Cron expression has no future occurrence");
            if (calendar is null) return next;
            var date = LocalDate(next, zone);
            for (var i = 0; !calendar.Works(date); date = date.AddDays(1)) if (++i > MaxDays) throw new ArgumentException("The calendar has no working day");
            if (date == LocalDate(next, zone)) return next;
            var morning = ToUtc(date, TimeOnly.MinValue, zone);
            if (cron is null) return morning;
            if (morning > DateTime.UtcNow.AddDays(MaxDays * 3)) throw new ArgumentException("Cron expression has no occurrence on a working day");
            after = morning.AddTicks(-1);
        }
    }

    public static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    /// <summary>Like cron: a time that daylight saving skips becomes the first moment after the gap; a repeated one is its first occurrence.</summary>
    internal static DateTime ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    public static void Validate(Schedule schedule, WorkCalendar? calendar = null)
    {
        if (string.IsNullOrWhiteSpace(schedule.TimeZoneId)) throw new ArgumentException("Time zone required");
        if (schedule.MisfirePolicy is not ("Coalesce" or "Skip" or "CatchUp")) throw new ArgumentException("Invalid misfire policy");
        if (schedule.OverlapPolicy is not (OverlapPolicies.Allow or OverlapPolicies.Skip or OverlapPolicies.Wait)) throw new ArgumentException("Invalid overlap policy");
        // A run that waited is late, and "Skip" would then drop it.
        if (schedule is { OverlapPolicy: OverlapPolicies.Wait, MisfirePolicy: "Skip" }) throw new ArgumentException("Waiting for the previous run needs another missed-run policy than Skip");
        if (schedule is { Cron: not null, Rule: not null }) throw new ArgumentException("Use either a cron expression or a calendar rule");
        if (schedule.Cron is null && schedule.Rule is null && schedule.IntervalSeconds is < 10 or > 31536000) throw new ArgumentException("Invalid interval");
        if (schedule.Cron?.Length > 120 || schedule.TimeZoneId.Length > 120 || schedule.HolidayCalendar?.Length > 64) throw new ArgumentException("Invalid calendar schedule");
        if (schedule.Rule is { } rule) CalendarRule.Parse(rule).Validate();
        _ = Next(schedule, DateTime.UtcNow, calendar);
    }
}

/// <summary>What happens when a schedule is due while its previous run has not finished.</summary>
public static class OverlapPolicies { public const string Allow = "Allow", Skip = "Skip", Wait = "Wait"; }
