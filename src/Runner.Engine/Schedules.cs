using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Runner.Engine;

public sealed record ScheduleRunView(Guid Id, DateTime DueUtc, bool Manual, bool Missed, DateTime? DeadlineUtc, Guid? JobId, string Outcome,
    DateTime? FinishedUtc, double? DurationMilliseconds, string? ErrorCode,
    IReadOnlyDictionary<string, double>? Measures = null, IReadOnlyList<string>? Unusual = null, bool Accepted = false, DateOnly? Day = null, RunChanges? Changes = null);
/// <param name="WaitingFor">The unfinished job that the next run waits for.</param>
/// <param name="DaysWaiting">Days of a requested range that have not started yet.</param>
/// <param name="LearnedRuns">Usual runs known so far when <see cref="Schedule.WatchUnusual"/> is on; alerts start at <see cref="UsualRuns.Needed"/>.</param>
public sealed record ScheduleDetails(Schedule Schedule, IReadOnlyList<DateTime> Upcoming, IReadOnlyList<ScheduleRunView> Runs, int LearnedRuns = 0, int NeededRuns = UsualRuns.Needed, Guid? WaitingFor = null, int DaysWaiting = 0);
/// <param name="Values">The parameters that depend on the day, with their values for it.</param>
public sealed record RangeDay(DateOnly Day, IReadOnlyList<RunDates.Change> Values);

/// <summary>Editable part of a schedule. The job type never changes; create another schedule for another handler.</summary>
public sealed record ScheduleEdit(string? Name, string Payload, string? PackageId, string? PackageVersion, int IntervalSeconds, string? Cron,
    string TimeZoneId, string MisfirePolicy, int? DeadlineSeconds, int? MaxAttempts = null, bool? WatchUnusual = null,
    string? OverlapPolicy = null, string? Rule = null, string? HolidayCalendar = null);
/// <summary><see cref="Busy"/>: the previous run has not finished and the schedule does not allow a second one.</summary>
public enum ScheduleChange { Done, NotFound, Conflict, Busy }

/// <summary>Operator actions on schedules and the deadline check. Everything is a conditional database write, so any node may act.</summary>
public sealed class ScheduleService(IDbContextFactory<RunnerDb> factory, IOptions<RunnerOptions>? runner = null, AlertSignals? alerts = null)
{
    public const int MinDeadlineSeconds = 60, MaxDeadlineSeconds = 86400, UpcomingCount = 5, RunsPageSize = 20;
    public const string MissedCode = "schedule_missed";

    /// <summary>Throws the same exceptions as <see cref="CalendarSchedule.Validate"/> for an invalid schedule.</summary>
    public static void Validate(Schedule schedule, WorkCalendar? calendar = null)
    {
        if (schedule.Name is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 120)) throw new ArgumentException("Invalid schedule name");
        if (schedule.DeadlineSeconds is < MinDeadlineSeconds or > MaxDeadlineSeconds) throw new ArgumentException("Invalid deadline");
        if (schedule.MaxAttempts is < 1 or > 20) throw new ArgumentException("Invalid attempt limit");
        CalendarSchedule.Validate(schedule, calendar);
    }

    public async Task<ScheduleDetails?> GetAsync(Guid id, int page, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (schedule is null) return null;
        var runs = await db.ScheduleRuns.AsNoTracking().Where(x => x.ScheduleId == id).OrderByDescending(x => x.DueUtc).ThenBy(x => x.Id)
            .Skip(Math.Clamp(page, 0, 10000) * RunsPageSize).Take(RunsPageSize).ToListAsync(ct);
        var jobIds = runs.Where(x => x.JobId != null).Select(x => x.JobId!.Value).ToArray();
        var jobs = await db.Jobs.AsNoTracking().Where(x => jobIds.Contains(x.Id)).Select(x => new { x.Id, x.State, x.FinishedUtc, x.ErrorCode }).ToDictionaryAsync(x => x.Id, ct);
        var attempts = await db.Attempts.AsNoTracking().Where(x => jobIds.Contains(x.JobId)).Select(x => new { x.JobId, x.Attempt, x.StartedUtc, x.DurationMilliseconds }).ToListAsync(ct);
        var durations = attempts.GroupBy(x => x.JobId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartedUtc).First().DurationMilliseconds);
        var measured = await db.RunMeasurements.AsNoTracking().Where(x => jobIds.Contains(x.JobId)).ToDictionaryAsync(x => x.JobId, ct);
        var changed = await db.RunDifferences.AsNoTracking().Where(x => jobIds.Contains(x.JobId)).ToDictionaryAsync(x => x.JobId, ct);
        var daysWaiting = await db.ScheduleRuns.CountAsync(x => x.ScheduleId == id && x.Waiting, ct);
        var learned = await db.RunMeasurements.CountAsync(x => x.ScheduleId == id && (x.UnusualJson == null || x.Accepted), ct);
        var calendar = schedule.HolidayCalendar is null || await db.HolidayCalendars.AsNoTracking().SingleOrDefaultAsync(x => x.Name == schedule.HolidayCalendar, ct) is not { } record ? null : WorkCalendar.From(record);
        var waiting = schedule is { Enabled: true, OverlapPolicy: OverlapPolicies.Wait } && schedule.NextUtc <= DateTime.UtcNow && await PreviousRunActiveAsync(db, id, ct) ? schedule.LastJobId : null;
        return new(schedule, Upcoming(schedule, calendar), runs.Select(r =>
        {
            var job = r.JobId is { } j ? jobs.GetValueOrDefault(j) : null;
            var known = r.JobId is { } m ? measured.GetValueOrDefault(m) : null;
            return new ScheduleRunView(r.Id, r.DueUtc, r.Manual, r.Missed, r.CheckUtc, r.JobId,
                r.JobId is null ? r.Waiting ? "Waiting" : r.Overlapped ? "Skipped" : "NotStarted" : job?.State.ToString() ?? "Expired", job?.FinishedUtc,
                r.JobId is { } key ? durations.GetValueOrDefault(key) : null, job?.ErrorCode,
                UsualRuns.Parse<Dictionary<string, double>>(known?.MeasuresJson), UsualRuns.Parse<string[]>(known?.UnusualJson), known?.Accepted ?? false, r.Day,
                r.JobId is { } c && changed.GetValueOrDefault(c) is { } difference ? RunChanges.From(difference) : null);
        }).ToList(), learned, WaitingFor: waiting, DaysWaiting: daysWaiting);
    }

    private static List<DateTime> Upcoming(Schedule schedule, WorkCalendar? calendar)
    {
        var result = new List<DateTime>();
        if (!schedule.Enabled) return result;
        var next = schedule.NextUtc;
        while (result.Count < UpcomingCount)
        {
            result.Add(next);
            try { next = CalendarSchedule.Next(schedule, next, calendar); }
            catch (ArgumentException) { break; } // A cron expression can run out of future occurrences.
        }
        return result;
    }

    public async Task<ScheduleChange> UpdateAsync(Guid id, ScheduleEdit edit, int revision, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var current = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (current is null) return ScheduleChange.NotFound;
        if (current.Revision != revision) return ScheduleChange.Conflict;
        var updated = new Schedule { Id = id, Type = current.Type, Enabled = current.Enabled, Name = edit.Name, Payload = edit.Payload, PackageId = edit.PackageId,
            PackageVersion = edit.PackageVersion, IntervalSeconds = edit.IntervalSeconds, Cron = edit.Cron, TimeZoneId = edit.TimeZoneId,
            MisfirePolicy = edit.MisfirePolicy, DeadlineSeconds = edit.DeadlineSeconds, MaxAttempts = edit.MaxAttempts ?? current.MaxAttempts, WatchUnusual = edit.WatchUnusual ?? current.WatchUnusual,
            OverlapPolicy = edit.OverlapPolicy ?? current.OverlapPolicy, Rule = edit.Rule, HolidayCalendar = edit.HolidayCalendar };
        var calendar = await WorkCalendar.LoadAsync(db, updated.HolidayCalendar, ct);
        Validate(updated, calendar);
        // Only a timing change moves the calendar; renaming a schedule must not postpone its next run.
        var retimed = current.Cron != updated.Cron || current.TimeZoneId != updated.TimeZoneId || current.Rule != updated.Rule || current.HolidayCalendar != updated.HolidayCalendar ||
            (updated.Cron is null && updated.Rule is null && current.IntervalSeconds != updated.IntervalSeconds);
        var next = CalendarSchedule.Next(updated, now, calendar);
        var query = db.Schedules.Where(x => x.Id == id && x.Revision == revision);
        // A timing-neutral edit leaves NextUtc out of the write: the scheduler may advance it at the same moment.
        var changed = await query.ExecuteUpdateAsync(s =>
        {
            s.SetProperty(x => x.Name, updated.Name).SetProperty(x => x.Payload, updated.Payload)
                .SetProperty(x => x.PackageId, updated.PackageId).SetProperty(x => x.PackageVersion, updated.PackageVersion)
                .SetProperty(x => x.IntervalSeconds, updated.IntervalSeconds).SetProperty(x => x.Cron, updated.Cron)
                .SetProperty(x => x.TimeZoneId, updated.TimeZoneId).SetProperty(x => x.MisfirePolicy, updated.MisfirePolicy)
                .SetProperty(x => x.DeadlineSeconds, updated.DeadlineSeconds).SetProperty(x => x.MaxAttempts, updated.MaxAttempts)
                .SetProperty(x => x.WatchUnusual, updated.WatchUnusual).SetProperty(x => x.OverlapPolicy, updated.OverlapPolicy)
                .SetProperty(x => x.Rule, updated.Rule).SetProperty(x => x.HolidayCalendar, updated.HolidayCalendar).SetProperty(x => x.Revision, x => x.Revision + 1);
            if (retimed) s.SetProperty(x => x.NextUtc, next);
        }, ct);
        // Switching off forgets what was learned, so switching on again starts afresh: useful after the work itself has changed.
        if (changed == 1 && !updated.WatchUnusual) await db.RunMeasurements.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        return changed == 1 ? ScheduleChange.Done : ScheduleChange.Conflict;
    }

    /// <summary>"This was normal": later runs may look like this one, and its alert is settled.</summary>
    public async Task<bool> AcceptRunAsync(Guid id, Guid jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.RunMeasurements.Where(x => x.JobId == jobId && x.ScheduleId == id && x.UnusualJson != null).ExecuteUpdateAsync(s => s.SetProperty(x => x.Accepted, true), ct) == 0) return false;
        await db.Alerts.Where(x => x.JobId == jobId && x.ErrorCode == UsualRuns.Code).ExecuteUpdateAsync(s => s.SetProperty(x => x.Acknowledged, true), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Pause or resume. Resuming starts at the next future occurrence; repeating the current state changes nothing.</summary>
    public async Task<ScheduleChange> SetEnabledAsync(Guid id, bool enabled, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (schedule is null) return ScheduleChange.NotFound;
            if (schedule.Enabled == enabled) return ScheduleChange.Done;
            var next = enabled ? CalendarSchedule.Next(schedule, now, await WorkCalendar.LoadAsync(db, schedule.HolidayCalendar, ct)) : schedule.NextUtc;
            var query = db.Schedules.Where(x => x.Id == id && x.Revision == schedule.Revision);
            if (await query.ExecuteUpdateAsync(s =>
                {
                    s.SetProperty(x => x.Enabled, enabled).SetProperty(x => x.Revision, x => x.Revision + 1);
                    if (enabled) s.SetProperty(x => x.NextUtc, next);
                }, ct) == 1) return ScheduleChange.Done;
        }
        return ScheduleChange.Conflict;
    }

    /// <summary>Queues one job now without moving the calendar; works on a paused schedule too.</summary>
    public async Task<(ScheduleChange Change, Guid? JobId)> RunNowAsync(Guid id, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (schedule is null) return (ScheduleChange.NotFound, null);
        if (schedule.OverlapPolicy != OverlapPolicies.Allow && await PreviousRunActiveAsync(db, id, ct)) return (ScheduleChange.Busy, schedule.LastJobId);
        if (!await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) return (ScheduleChange.Conflict, null);
        var job = await JobForAsync(db, schedule, CalendarSchedule.LocalDate(now, TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId)), $"schedule:{id}:manual:{Guid.NewGuid():N}", now, ct);
        db.Jobs.Add(job);
        await db.Schedules.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastJobId, job.Id), ct);
        db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = id, DueUtc = now, JobId = job.Id, Manual = true });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (ScheduleChange.Done, job.Id);
    }

    /// <summary>A job of the schedule that works with the dates of one day.</summary>
    internal static async Task<Job> JobForAsync(RunnerDb db, Schedule schedule, DateOnly day, string key, DateTime now, CancellationToken ct) => new()
    {
        CreatedUtc = now, Type = schedule.Type, PackageId = schedule.PackageId, PackageVersion = schedule.PackageVersion, MaxAttempts = schedule.MaxAttempts,
        Payload = RunDates.Any(schedule.Payload) ? RunDates.Resolve(schedule.Payload, day, await WorkCalendar.LoadAsync(db, schedule.HolidayCalendar, ct)) : schedule.Payload,
        IdempotencyKey = key, AvailableUtc = now, PriorityUtc = now
    };

    // ---- A range of days again -------------------------------------------------------------------------------------

    public const int MaxRangeDays = 100;

    /// <summary>The runs a range would start. Throws <see cref="ArgumentException"/> with a text for the operator when it cannot run.</summary>
    /// <param name="every">Also days on which the schedule does not run.</param>
    public async Task<List<RangeDay>?> RangeAsync(Guid id, DateOnly from, DateOnly to, bool every, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) is { } schedule ? await RangeAsync(db, schedule, from, to, every, now, ct) : null;
    }

    private static async Task<List<RangeDay>> RangeAsync(RunnerDb db, Schedule schedule, DateOnly from, DateOnly to, bool every, DateTime now, CancellationToken ct)
    {
        if (from > to) throw new ArgumentException("The first day is after the last one");
        if (to > CalendarSchedule.LocalDate(now, TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId))) throw new ArgumentException("The range ends in the future");
        if (to.DayNumber - from.DayNumber > 3660) throw new ArgumentException("The range is longer than ten years");
        var calendar = await WorkCalendar.LoadAsync(db, schedule.HolidayCalendar, ct);
        var changes = new List<RunDates.Change>();
        RunDates.Resolve(schedule.Payload, from, calendar, changes);
        // Without a changing date every run would do the same work.
        if (changes.Count == 0) throw new ArgumentException("No parameter of this schedule changes with the day. Choose a changing date for a parameter and save first");
        var days = RunDates.Days(schedule, from, to, every, calendar);
        if (days.Count == 0) throw new ArgumentException("The schedule does not run on any of these days");
        if (days.Count > MaxRangeDays) throw new ArgumentException($"These are {days.Count} runs; at most {MaxRangeDays} can be started at once");
        return [.. days.Select(day => { var values = new List<RunDates.Change>(); RunDates.Resolve(schedule.Payload, day, calendar, values); return new RangeDay(day, values); })];
    }

    /// <summary>Queues one run for each day of a range; the scheduler starts them one after the other, oldest first.</summary>
    public async Task<(ScheduleChange Change, int Days)> RunRangeAsync(Guid id, DateOnly from, DateOnly to, bool every, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (schedule is null) return (ScheduleChange.NotFound, 0);
        var days = await RangeAsync(db, schedule, from, to, every, now, ct);
        if (await db.ScheduleRuns.AnyAsync(x => x.ScheduleId == id && x.Waiting, ct) || await RangeRunActiveAsync(db, id, ct)) return (ScheduleChange.Busy, 0);
        // Milliseconds keep the rows in order and apart from each other.
        db.ScheduleRuns.AddRange(days.Select((x, i) => new ScheduleRun { ScheduleId = id, DueUtc = now.AddMilliseconds(i), Manual = true, Day = x.Day, Waiting = true }));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (ScheduleChange.Done, days.Count);
    }

    /// <summary>Gives up the days that have not started; a day that is running is finished.</summary>
    public async Task<int> StopRangeAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScheduleRuns.Where(x => x.ScheduleId == id && x.Waiting).ExecuteDeleteAsync(ct);
    }

    /// <summary>Whether a day of a range is running. Decide under <see cref="Admission.LockAsync"/>.</summary>
    internal static Task<bool> RangeRunActiveAsync(RunnerDb db, Guid id, CancellationToken ct) =>
        db.ScheduleRuns.AnyAsync(x => x.ScheduleId == id && x.Day != null && db.Jobs.Any(j => j.Id == x.JobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked)), ct);

    /// <summary>Whether the newest job of the schedule is unfinished (a retry that is still to come counts). Decide under <see cref="Admission.LockAsync"/>.</summary>
    internal static async Task<bool> PreviousRunActiveAsync(RunnerDb db, Guid id, CancellationToken ct) =>
        await db.Schedules.Where(x => x.Id == id).Select(x => x.LastJobId).SingleOrDefaultAsync(ct) is { } last &&
        await db.Jobs.AnyAsync(x => x.Id == last && (x.State == JobState.Pending || x.State == JobState.Running || x.State == JobState.Blocked), ct);

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The schedule row goes first: it serializes with a dispatch that is about to add a run.
        if (await db.Schedules.Where(x => x.Id == id).ExecuteDeleteAsync(ct) == 0) return false;
        await db.ScheduleRuns.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await db.RunMeasurements.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await db.RunBaselines.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // ---- Holiday calendars -----------------------------------------------------------------------------------------

    public const int MaxHolidays = 1000;

    /// <summary>Saves a calendar and plans every schedule that uses it again, in one transaction. Throws <see cref="ArgumentException"/> when it is not valid.</summary>
    public async Task SaveCalendarAsync(string name, int[] daysOff, IReadOnlyDictionary<DateOnly, string> dates, DateTime now, CancellationToken ct)
    {
        if (name.Length is 0 or > 64 || name.Trim() != name || name.Any(char.IsControl) || name.Contains('/')) throw new ArgumentException("Enter a name of at most 64 characters");
        daysOff = [.. daysOff.Distinct()];
        if (daysOff.Any(x => x is < 0 or > 6) || daysOff.Length > 6) throw new ArgumentException("At least one day of the week must be a working day");
        if (dates.Count > MaxHolidays || dates.Any(x => x.Value.Length > 100)) throw new ArgumentException($"At most {MaxHolidays} dates with descriptions of 100 characters are allowed");
        var record = new HolidayCalendar { Name = name, DaysOffJson = System.Text.Json.JsonSerializer.Serialize(daysOff), DatesJson = System.Text.Json.JsonSerializer.Serialize(dates), UpdatedUtc = now };
        var calendar = WorkCalendar.From(record);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct); // Orders this with dispatch, which holds the same lock.
        if (await db.HolidayCalendars.Where(x => x.Name == name).ExecuteUpdateAsync(s => s.SetProperty(x => x.DaysOffJson, record.DaysOffJson).SetProperty(x => x.DatesJson, record.DatesJson).SetProperty(x => x.UpdatedUtc, now), ct) == 0)
        { db.HolidayCalendars.Add(record); await db.SaveChangesAsync(ct); }
        foreach (var schedule in await db.Schedules.AsNoTracking().Where(x => x.HolidayCalendar == name).ToListAsync(ct))
        {
            DateTime next;
            try { next = CalendarSchedule.Next(schedule, now, calendar); }
            catch (ArgumentException) { throw new ArgumentException($"With this calendar the schedule \"{schedule.Name ?? schedule.Type}\" would never run again"); }
            // An occurrence that is already due keeps its time; dispatch checks its day against the new calendar.
            await db.Schedules.Where(x => x.Id == schedule.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision + 1)
                .SetProperty(x => x.NextUtc, x => x.NextUtc > now ? next : x.NextUtc), ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Removes a calendar unless a schedule uses it.</summary>
    public async Task<ScheduleChange> DeleteCalendarAsync(string name, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.Schedules.AnyAsync(x => x.HolidayCalendar == name, ct)) return ScheduleChange.Busy;
        return await db.HolidayCalendars.Where(x => x.Name == name).ExecuteDeleteAsync(ct) == 1 ? ScheduleChange.Done : ScheduleChange.NotFound;
    }

    /// <summary>
    /// Raises one <c>schedule_missed</c> alert per occurrence that has not succeeded by its deadline. The settling write and the
    /// alert commit together, so competing schedulers cannot alert twice.
    /// </summary>
    public async Task<int> CheckDeadlinesAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var raised = 0;
        // Occurrences that never got a job: the queue is full or the package is paused.
        var stuck = await db.Schedules.AsNoTracking().Where(x => x.Enabled && x.DeadlineSeconds != null && x.NextUtc <= now &&
                !db.ScheduleRuns.Any(r => r.ScheduleId == x.Id && r.DueUtc == x.NextUtc && !r.Manual))
            .OrderBy(x => x.NextUtc).Take(1000).ToListAsync(ct);
        foreach (var schedule in stuck.Where(x => x.NextUtc.AddSeconds(x.DeadlineSeconds!.Value) <= now))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // A no-op write locks the schedule row, so dispatch and another checker wait for this decision.
            var due = await db.Schedules.Where(x => x.Id == schedule.Id && x.Enabled && x.NextUtc == schedule.NextUtc && x.Revision == schedule.Revision)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision), ct);
            if (due == 0 || await db.ScheduleRuns.AnyAsync(x => x.ScheduleId == schedule.Id && x.DueUtc == schedule.NextUtc && !x.Manual, ct)) continue;
            db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = schedule.Id, DueUtc = schedule.NextUtc, Missed = true });
            AddAlert(db, schedule.Id, schedule.Type, null, now);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
            raised++;
        }
        var open = await db.ScheduleRuns.AsNoTracking().Where(x => x.CheckUtc <= now).OrderBy(x => x.CheckUtc).Take(500).ToListAsync(ct);
        foreach (var run in open)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var succeeded = run.JobId is { } jobId && await db.Jobs.AnyAsync(x => x.Id == jobId && x.State == JobState.Succeeded && x.FinishedUtc <= run.CheckUtc, ct);
            if (await db.ScheduleRuns.Where(x => x.Id == run.Id && x.CheckUtc != null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CheckUtc, (DateTime?)null).SetProperty(x => x.Missed, !succeeded), ct) == 0) continue;
            if (!succeeded)
            {
                var type = await db.Schedules.Where(x => x.Id == run.ScheduleId).Select(x => x.Type).SingleOrDefaultAsync(ct) ?? "";
                AddAlert(db, run.ScheduleId, type, run.JobId, now);
                await db.SaveChangesAsync(ct); raised++;
            }
            await tx.CommitAsync(ct);
        }
        if (raised > 0) alerts?.Pulse();
        return raised;
    }

    private static void AddAlert(RunnerDb db, Guid scheduleId, string type, Guid? jobId, DateTime now) =>
        db.Alerts.Add(new JobAlert { Id = Guid.NewGuid(), JobId = jobId ?? Guid.Empty, ScheduleId = scheduleId, JobType = type,
            CreatedUtc = now, ErrorCode = MissedCode, NextDeliveryUtc = now });
}
