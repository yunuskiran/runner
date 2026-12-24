using System.Globalization;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>One message a day: what ran yesterday, what failed or was unusual, and what runs today. Names, codes and counts only.</summary>
public static class DailySummary
{
    public const string GroupPrefix = "summary:";
    private const int MaxNames = 10, MaxPlanned = 15;

    public static TimeOnly? Time(AlertRouteDefinition x) => TimeOnly.TryParseExact(x.Summary, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
    public static TimeZoneInfo Zone(AlertRouteDefinition x) => TimeZoneInfo.TryFindSystemTimeZoneById(x.TimeZoneId ?? "UTC", out var zone) ? zone : TimeZoneInfo.Utc;

    /// <summary>The next time after <paramref name="now"/>, or null without a summary.</summary>
    public static DateTime? Next(AlertRouteDefinition x, DateTime now)
    {
        if (Time(x) is not { } time) return null;
        var zone = Zone(x); var day = CalendarSchedule.LocalDate(now, zone); var at = CalendarSchedule.ToUtc(day, time, zone);
        return at > now ? at : CalendarSchedule.ToUtc(day.AddDays(1), time, zone);
    }

    /// <param name="today">The day of the message; the summary is about the day before.</param>
    public static async Task<AlertMessage> ComposeAsync(RunnerDb db, AlertRouteDefinition definition, DateOnly today, DateTime now, CancellationToken ct)
    {
        var zone = Zone(definition); var from = CalendarSchedule.ToUtc(today.AddDays(-1), TimeOnly.MinValue, zone); var to = CalendarSchedule.ToUtc(today, TimeOnly.MinValue, zone); var end = CalendarSchedule.ToUtc(today.AddDays(1), TimeOnly.MinValue, zone);
        var chosen = definition.Schedules is { Length: > 0 } ids ? ids : null;
        var jobs = db.Jobs.AsNoTracking().Where(x => x.FinishedUtc >= from && x.FinishedUtc < to && (x.State == JobState.Succeeded || x.State == JobState.DeadLetter || x.State == JobState.Cancelled));
        if (chosen is not null) jobs = jobs.Where(x => db.ScheduleRuns.Any(r => r.JobId == x.Id && chosen.Contains(r.ScheduleId)));
        var counts = await jobs.GroupBy(x => x.State).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        int Count(JobState state) => counts.GetValueOrDefault(state); var total = counts.Values.Sum(); var failed = Count(JobState.DeadLetter);
        var schedules = (await db.Schedules.AsNoTracking().Where(x => chosen == null || chosen.Contains(x.Id)).ToListAsync(ct)).ToDictionary(x => x.Id);
        string Name(Guid? id, string type) => Clean(id is { } known && schedules.TryGetValue(known, out var x) ? x.Name ?? x.Type : type);

        var facts = new List<(string, string)>();
        if (total > 0) facts.Add(("Yesterday", $"{Runs(total)}: {string.Join(", ", new[] { (Count(JobState.Succeeded), "succeeded"), (failed, "failed"), (Count(JobState.Cancelled), "cancelled") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}"))}"));
        if (failed > 0)
        {
            var broken = await jobs.Where(x => x.State == JobState.DeadLetter).OrderBy(x => x.FinishedUtc).Take(500)
                .Select(x => new { x.Type, x.ErrorCode, Schedule = db.ScheduleRuns.Where(r => r.JobId == x.Id).Select(r => (Guid?)r.ScheduleId).FirstOrDefault() }).ToListAsync(ct);
            facts.Add(("Failed", Names(broken.Select(x => $"{Name(x.Schedule, x.Type)} ({x.ErrorCode ?? "no reason"})"))));
        }
        var missed = await db.ScheduleRuns.AsNoTracking().Where(x => x.Missed && x.DueUtc >= from && x.DueUtc < to && (chosen == null || chosen.Contains(x.ScheduleId))).OrderBy(x => x.DueUtc).Take(500).Select(x => x.ScheduleId).ToListAsync(ct);
        if (missed.Count > 0) facts.Add(("Missed the deadline", Names(missed.Select(x => Name(x, "deleted schedule")))));
        var unusual = await db.RunMeasurements.AsNoTracking().Where(x => x.UnusualJson != null && !x.Accepted && x.FinishedUtc >= from && x.FinishedUtc < to && (chosen == null || chosen.Contains(x.ScheduleId))).OrderBy(x => x.FinishedUtc).Take(500)
            .Select(x => new { x.ScheduleId, x.UnusualJson }).ToListAsync(ct);
        if (unusual.Count > 0) facts.Add(("Unusual", Names(unusual.Select(x => $"{Name(x.ScheduleId, "deleted schedule")}: {Clean(UsualRuns.Parse<string[]>(x.UnusualJson)?.FirstOrDefault() ?? "differs")}"))));

        var calendars = (await db.HolidayCalendars.AsNoTracking().ToListAsync(ct)).ToDictionary(x => x.Name, WorkCalendar.From);
        var planned = schedules.Values.Where(x => x.Enabled && x.NextUtc < end).Select(x => (Schedule: x, Times: Today(x, now, end, x.HolidayCalendar is null ? null : calendars.GetValueOrDefault(x.HolidayCalendar)))).Where(x => x.Times.Count > 0).OrderBy(x => x.Times.First).ToList();
        facts.Add(("Today", planned.Count == 0 ? "Nothing is planned" : string.Join("; ", planned.Take(MaxPlanned).Select(x => $"{Local(x.Times.First)} {Clean(x.Schedule.Name ?? x.Schedule.Type)}{(x.Times.Count == 1 ? "" : $" ({(x.Times.Count > MaxTimes ? "more than " + MaxTimes : x.Times.Count)} times)")}"))
            + (planned.Count > MaxPlanned ? $"; {planned.Count - MaxPlanned} more" : "")));
        var windows = await db.MaintenanceWindows.AsNoTracking().Where(x => x.FromUtc < end && x.ToUtc > now).OrderBy(x => x.FromUtc).ToListAsync(ct);
        if (windows.Count > 0) facts.Add(("Maintenance", "Nothing starts " + string.Join(" and ", windows.Select(x => $"from {Moment(x.FromUtc)} to {Moment(x.ToUtc)}"))));
        facts.Add(("Times", zone.Id));
        var title = total == 0 ? "nothing ran yesterday" : failed == 0 ? $"all {Runs(total)} of yesterday ended without a failure" : $"{failed} of {Runs(total)} failed yesterday";
        return new($"Daily summary: {title}", facts, definition.DashboardUrl);

        string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        string Moment(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private const int MaxTimes = 1000;
    private static (DateTime First, int Count) Today(Schedule schedule, DateTime now, DateTime end, WorkCalendar? calendar)
    {
        var first = schedule.NextUtc > now ? schedule.NextUtc : now; var count = 1;
        // A plain interval needs no walk through its occurrences.
        if (schedule.Cron is null && schedule.Rule is null && calendar is null) return (first, Math.Min(MaxTimes + 1, 1 + (int)((end - first).TotalSeconds - 0.001) / Math.Max(1, schedule.IntervalSeconds)));
        try { for (var next = CalendarSchedule.Next(schedule, first, calendar); next < end && count <= MaxTimes; next = CalendarSchedule.Next(schedule, next, calendar)) count++; }
        catch (ArgumentException) { }
        return (first, count);
    }

    private static string Runs(int count) => count == 1 ? "1 run" : $"{count} runs";
    private static string Clean(string text) => string.Concat(text.Select(x => char.IsControl(x) ? ' ' : x));
    private static string Names(IEnumerable<string> all)
    {
        var groups = all.GroupBy(x => x).Select(g => g.Count() == 1 ? g.Key : $"{g.Key} {g.Count()} times").ToList();
        return string.Join("; ", groups.Take(MaxNames)) + (groups.Count > MaxNames ? $"; {groups.Count - MaxNames} more" : "");
    }
}
