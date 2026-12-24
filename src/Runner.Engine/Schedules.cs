using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Runner.Engine;

public sealed record ScheduleRunView(Guid Id, DateTime DueUtc, bool Manual, bool Missed, DateTime? DeadlineUtc, Guid? JobId, string Outcome,
    DateTime? FinishedUtc, double? DurationMilliseconds, string? ErrorCode,
    IReadOnlyDictionary<string, double>? Measures = null, IReadOnlyList<string>? Unusual = null, bool Accepted = false, DateOnly? Day = null, RunChanges? Changes = null, string? Cause = null, string? After = null, string? File = null);
/// <param name="WaitingFor">The unfinished job that the next run waits for.</param>
/// <param name="DaysWaiting">Days of a requested range that have not started yet.</param>
/// <param name="LearnedRuns">Usual runs known so far when <see cref="Schedule.WatchUnusual"/> is on; alerts start at <see cref="UsualRuns.Needed"/>.</param>
public sealed record ScheduleDetails(Schedule Schedule, IReadOnlyList<DateTime> Upcoming, IReadOnlyList<ScheduleRunView> Runs, int LearnedRuns = 0, int NeededRuns = UsualRuns.Needed, Guid? WaitingFor = null, int DaysWaiting = 0, DateTime? ExpectedUtc = null);
/// <param name="Values">The parameters that depend on the day, with their values for it.</param>
public sealed record RangeDay(DateOnly Day, IReadOnlyList<RunDates.Change> Values);

/// <summary>Editable part of a schedule. The job type never changes; create another schedule for another handler.</summary>
public sealed record ScheduleEdit(string? Name, string Payload, string? PackageId, string? PackageVersion, int IntervalSeconds, string? Cron,
    string TimeZoneId, string MisfirePolicy, int? DeadlineSeconds, int? MaxAttempts = null, bool? WatchUnusual = null,
    string? OverlapPolicy = null, string? Rule = null, string? HolidayCalendar = null, Guid? OnSuccessId = null, Guid? OnFailureId = null, string? ReadyBy = null, string? Resource = null);
/// <summary><see cref="Busy"/>: the previous run has not finished and the schedule does not allow a second one. <see cref="NeedsFile"/>: only an arriving file can start it.</summary>
public enum ScheduleChange { Done, NotFound, Conflict, Busy, NeedsFile }

/// <summary>Operator actions on schedules and the deadline check. Everything is a conditional database write, so any node may act.</summary>
public sealed class ScheduleService(IDbContextFactory<RunnerDb> factory, IOptions<RunnerOptions>? runner = null, AlertSignals? alerts = null)
{
    public const int MinDeadlineSeconds = 60, MaxDeadlineSeconds = 86400, UpcomingCount = 5, RunsPageSize = 20;
    public const string MissedCode = "schedule_missed";
    public const string NeedsFileText = "A schedule that receives a file cannot have a timetable: pause it, and it starts only when a file arrives";

    /// <summary>Throws the same exceptions as <see cref="CalendarSchedule.Validate"/> for an invalid schedule.</summary>
    public static void Validate(Schedule schedule, WorkCalendar? calendar = null)
    {
        if (schedule.Name is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 120)) throw new ArgumentException("Invalid schedule name");
        if (schedule.DeadlineSeconds is < MinDeadlineSeconds or > MaxDeadlineSeconds) throw new ArgumentException("Invalid deadline");
        if (!SharedResource.Valid(schedule.Resource)) throw new ArgumentException("Invalid label: at most 64 characters");
        if (!RunForecast.Valid(schedule.ReadyBy)) throw new ArgumentException("Invalid time by which the result is needed");
        if (schedule.MaxAttempts is < 1 or > 20) throw new ArgumentException("Invalid attempt limit");
        if (schedule.Enabled && RunFiles.Any(schedule.Payload)) throw new ArgumentException(NeedsFileText);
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
        var daysWaiting = await db.ScheduleRuns.CountAsync(x => x.ScheduleId == id && x.Waiting && x.Cause == null, ct);
        var sources = runs.Select(x => x.CauseId).OfType<Guid>().Distinct().ToArray();
        var names = await db.Schedules.AsNoTracking().Where(x => sources.Contains(x.Id)).Select(x => new { x.Id, Name = x.Name ?? x.Type }).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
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
                r.JobId is { } c && changed.GetValueOrDefault(c) is { } difference ? RunChanges.From(difference) : null,
                r.Cause, r.CauseId is { } from ? names.GetValueOrDefault(from) : null, RunFiles.Label(r.InputFile, r.InputFiles));
        }).ToList(), learned, WaitingFor: waiting, DaysWaiting: daysWaiting, ExpectedUtc: await db.ScheduleForecasts.Where(x => x.ScheduleId == id).Select(x => x.ExpectedUtc).SingleOrDefaultAsync(ct));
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
            OverlapPolicy = edit.OverlapPolicy ?? current.OverlapPolicy, Rule = edit.Rule, HolidayCalendar = edit.HolidayCalendar, OnSuccessId = edit.OnSuccessId, OnFailureId = edit.OnFailureId, ReadyBy = edit.ReadyBy, Resource = edit.Resource };
        var calendar = await WorkCalendar.LoadAsync(db, updated.HolidayCalendar, ct);
        Validate(updated, calendar);
        // Only a timing change moves the calendar; renaming a schedule must not postpone its next run.
        var retimed = current.Cron != updated.Cron || current.TimeZoneId != updated.TimeZoneId || current.Rule != updated.Rule || current.HolidayCalendar != updated.HolidayCalendar ||
            (updated.Cron is null && updated.Rule is null && current.IntervalSeconds != updated.IntervalSeconds);
        var next = CalendarSchedule.Next(updated, now, calendar);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two schedules that are linked to each other at the same moment must not form a circle.
        if (updated.HasFollowUp) await Admission.LockAsync(db, ct);
        await CheckFollowUpsAsync(db, updated, ct);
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
                .SetProperty(x => x.Rule, updated.Rule).SetProperty(x => x.HolidayCalendar, updated.HolidayCalendar)
                .SetProperty(x => x.OnSuccessId, updated.OnSuccessId).SetProperty(x => x.OnFailureId, updated.OnFailureId).SetProperty(x => x.ReadyBy, updated.ReadyBy).SetProperty(x => x.Resource, updated.Resource).SetProperty(x => x.Revision, x => x.Revision + 1);
            if (retimed) s.SetProperty(x => x.NextUtc, next);
        }, ct);
        // Switching off forgets what was learned, so switching on again starts afresh: useful after the work itself has changed.
        if (changed == 1 && !updated.WatchUnusual) await db.RunMeasurements.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        if (changed == 1 && (current.ReadyBy is not null || updated.ReadyBy is not null)) await RunForecast.PlanAsync(db, updated, now, ct);
        await tx.CommitAsync(ct);
        return changed == 1 ? ScheduleChange.Done : ScheduleChange.Conflict;
    }

    /// <summary>Throws <see cref="ArgumentException"/> when a follow-up does not exist or would lead back to the schedule itself.</summary>
    public static async Task CheckFollowUpsAsync(RunnerDb db, Schedule schedule, CancellationToken ct)
    {
        if (!schedule.HasFollowUp) return;
        var links = await db.Schedules.AsNoTracking().Where(x => x.OnSuccessId != null || x.OnFailureId != null).Select(x => new { x.Id, x.OnSuccessId, x.OnFailureId }).ToDictionaryAsync(x => x.Id, ct);
        var open = new Stack<Guid>(new[] { schedule.OnSuccessId, schedule.OnFailureId }.OfType<Guid>().Distinct()); var seen = new HashSet<Guid>(open);
        if (await db.Schedules.CountAsync(x => open.Contains(x.Id), ct) != open.Count) throw new ArgumentException("The schedule to start was not found");
        while (open.TryPop(out var id))
        {
            if (id == schedule.Id) throw new ArgumentException("These schedules would start each other in a circle");
            if (links.TryGetValue(id, out var next)) foreach (var other in new[] { next.OnSuccessId, next.OnFailureId }.OfType<Guid>()) if (seen.Add(other)) open.Push(other);
        }
    }

    /// <summary>Why a schedule cannot be deleted yet, or null.</summary>
    public async Task<string?> LinkedAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.FileTriggers.AnyAsync(x => x.ScheduleId == id, ct)) return "Files that arrive start this schedule. Remove that under Set up first";
        return await db.Schedules.AsNoTracking().Where(x => x.OnSuccessId == id || x.OnFailureId == id).Select(x => x.Name ?? x.Type).FirstOrDefaultAsync(ct) is { } name ? $"\"{name}\" starts this schedule when it ends. Change that first" : null;
    }

    /// <summary>Jobs that are tried again may be followed again. Call inside the transaction of the retry, under the admission lock.</summary>
    public static Task<int> FollowAgainAsync(RunnerDb db, Guid[] jobs, CancellationToken ct) =>
        db.ScheduleRuns.Where(x => x.JobId != null && jobs.Contains(x.JobId.Value) && (x.Day == null || x.Cause != null) && db.Schedules.Any(s => s.Id == x.ScheduleId && (s.OnSuccessId != null || s.OnFailureId != null)))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Follow, true), ct);

    /// <summary>The day whose dates a run worked with, so that a follow-up after midnight still means the same day.</summary>
    internal static async Task<DateOnly> DayOfRunAsync(RunnerDb db, Schedule schedule, ScheduleRun run, DateTime created, CancellationToken ct)
    {
        if (run.Day is { } day) return day;
        if (run.Manual) return CalendarSchedule.LocalDate(created, TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId));
        schedule.NextUtc = run.DueUtc; // A copy that is not saved: the occurrence that was dispatched.
        return RunDates.DayOf(schedule, created, await db.HolidayCalendars.AsNoTracking().SingleOrDefaultAsync(x => x.Name == schedule.HolidayCalendar, ct) is { } record ? WorkCalendar.From(record) : null);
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
            if (enabled && RunFiles.Any(schedule.Payload)) throw new ArgumentException(NeedsFileText);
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
        if (RunFiles.Any(schedule.Payload)) return (ScheduleChange.NeedsFile, null);
        if (schedule.OverlapPolicy != OverlapPolicies.Allow && await PreviousRunActiveAsync(db, id, ct)) return (ScheduleChange.Busy, schedule.LastJobId);
        if (!await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) return (ScheduleChange.Conflict, null);
        var job = await JobForAsync(db, schedule, CalendarSchedule.LocalDate(now, TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId)), $"schedule:{id}:manual:{Guid.NewGuid():N}", now, ct);
        db.Jobs.Add(job);
        await db.Schedules.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastJobId, job.Id), ct);
        db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = id, DueUtc = now, JobId = job.Id, Manual = true, Follow = schedule.HasFollowUp });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (ScheduleChange.Done, job.Id);
    }

    /// <summary>A job of the schedule that works with the dates of one day.</summary>
    internal static async Task<Job> JobForAsync(RunnerDb db, Schedule schedule, DateOnly day, string key, DateTime now, CancellationToken ct, string? file = null, string? files = null) => new()
    {
        CreatedUtc = now, Type = schedule.Type, PackageId = schedule.PackageId, PackageVersion = schedule.PackageVersion, MaxAttempts = schedule.MaxAttempts, Resource = schedule.Resource,
        Payload = WithFile(RunDates.Any(schedule.Payload) ? RunDates.Resolve(schedule.Payload, day, await WorkCalendar.LoadAsync(db, schedule.HolidayCalendar, ct)) : schedule.Payload, file, files),
        IdempotencyKey = key, AvailableUtc = now, PriorityUtc = now
    };

    private static string WithFile(string payload, string? file, string? files) => file is null ? payload : RunFiles.Resolve(payload, file, files);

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
        if (RunFiles.Any(schedule.Payload)) throw new ArgumentException("This schedule receives a file. Retry the job of that file instead");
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
        if (await db.ScheduleRuns.AnyAsync(x => x.ScheduleId == id && x.Day != null && x.Cause == null &&
                (x.Waiting || db.Jobs.Any(j => j.Id == x.JobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked))), ct)) return (ScheduleChange.Busy, 0);
        // Milliseconds keep the rows in order and apart from each other.
        db.ScheduleRuns.AddRange(days.Select((x, i) => new ScheduleRun { ScheduleId = id, DueUtc = now.AddMilliseconds(i), Manual = true, Day = x.Day, Waiting = true }));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (ScheduleChange.Done, days.Count);
    }

    /// <summary>Gives up the days that have not started; a day that is running is finished.</summary>
    public async Task<int> StopRangeAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScheduleRuns.Where(x => x.ScheduleId == id && x.Waiting && x.Cause == null).ExecuteDeleteAsync(ct);
    }

    /// <summary>Whether a run that had to wait for its turn (a day of a range, a file, a follow-up) is unfinished. Decide under <see cref="Admission.LockAsync"/>.</summary>
    internal static Task<bool> WaitingRunActiveAsync(RunnerDb db, Guid id, CancellationToken ct) =>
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
        await db.ScheduleForecasts.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await db.ScheduleFailures.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await db.Schedules.Where(x => x.OnSuccessId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.OnSuccessId, (Guid?)null), ct);
        await db.Schedules.Where(x => x.OnFailureId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.OnFailureId, (Guid?)null), ct);
        await db.FileArrivals.Where(x => db.FileTriggers.Any(t => t.Id == x.TriggerId && t.ScheduleId == id)).ExecuteDeleteAsync(ct);
        await db.FileTriggers.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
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
        var open = await db.ScheduleRuns.AsNoTracking().Where(x => x.CheckUtc <= now).OrderBy(x => x.CheckUtc).Take(500).ToListAsync(ct);
        // Nothing starts during maintenance, so that time does not count.
        var windows = stuck.Count + open.Count == 0 ? [] : await MaintenanceService.SinceAsync(db, stuck.Select(x => x.NextUtc).Concat(open.Select(x => x.DueUtc)).Min(), ct);
        foreach (var schedule in stuck.Where(x => MaintenanceService.Extend(x.NextUtc, x.NextUtc.AddSeconds(x.DeadlineSeconds!.Value), windows) <= now))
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
        foreach (var run in open)
        {
            // The time of a run that waited for its turn counts from its start.
            var from = run.Cause is null || windows.Count == 0 ? run.DueUtc : await db.Jobs.Where(x => x.Id == run.JobId).Select(x => (DateTime?)x.CreatedUtc).SingleOrDefaultAsync(ct) ?? run.DueUtc;
            var until = MaintenanceService.Extend(from, run.CheckUtc!.Value, windows);
            if (until > now) continue;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var succeeded = run.JobId is { } jobId && await db.Jobs.AnyAsync(x => x.Id == jobId && x.State == JobState.Succeeded && x.FinishedUtc <= until, ct);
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

    /// <summary>Warns before a result that is needed by a certain time is late.</summary>
    public async Task<int> CheckForecastsAsync(DateTime now, CancellationToken ct)
    {
        var raised = await RunForecast.CheckAsync(factory, now, ct);
        if (raised > 0) alerts?.Pulse();
        return raised;
    }

    private static void AddAlert(RunnerDb db, Guid scheduleId, string type, Guid? jobId, DateTime now) =>
        db.Alerts.Add(new JobAlert { Id = Guid.NewGuid(), JobId = jobId ?? Guid.Empty, ScheduleId = scheduleId, JobType = type,
            CreatedUtc = now, ErrorCode = MissedCode, NextDeliveryUtc = now });
}
