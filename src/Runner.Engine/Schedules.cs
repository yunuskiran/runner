using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Runner.Engine;

public sealed record ScheduleRunView(Guid Id, DateTime DueUtc, bool Manual, bool Missed, DateTime? DeadlineUtc, Guid? JobId, string Outcome,
    DateTime? FinishedUtc, double? DurationMilliseconds, string? ErrorCode,
    IReadOnlyDictionary<string, double>? Measures = null, IReadOnlyList<string>? Unusual = null, bool Accepted = false);
/// <param name="LearnedRuns">Usual runs known so far when <see cref="Schedule.WatchUnusual"/> is on; alerts start at <see cref="UsualRuns.Needed"/>.</param>
public sealed record ScheduleDetails(Schedule Schedule, IReadOnlyList<DateTime> Upcoming, IReadOnlyList<ScheduleRunView> Runs, int LearnedRuns = 0, int NeededRuns = UsualRuns.Needed);

/// <summary>Editable part of a schedule. The job type never changes; create another schedule for another handler.</summary>
public sealed record ScheduleEdit(string? Name, string Payload, string? PackageId, string? PackageVersion, int IntervalSeconds, string? Cron,
    string TimeZoneId, string MisfirePolicy, int? DeadlineSeconds, int? MaxAttempts = null, bool? WatchUnusual = null);
public enum ScheduleChange { Done, NotFound, Conflict }

/// <summary>Operator actions on schedules and the deadline check. Everything is a conditional database write, so any node may act.</summary>
public sealed class ScheduleService(IDbContextFactory<RunnerDb> factory, IOptions<RunnerOptions>? runner = null, AlertSignals? alerts = null)
{
    public const int MinDeadlineSeconds = 60, MaxDeadlineSeconds = 86400, UpcomingCount = 5, RunsPageSize = 20;
    public const string MissedCode = "schedule_missed";

    /// <summary>Throws the same exceptions as <see cref="CalendarSchedule.Validate"/> for an invalid schedule.</summary>
    public static void Validate(Schedule schedule)
    {
        if (schedule.Name is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 120)) throw new ArgumentException("Invalid schedule name");
        if (schedule.DeadlineSeconds is < MinDeadlineSeconds or > MaxDeadlineSeconds) throw new ArgumentException("Invalid deadline");
        if (schedule.MaxAttempts is < 1 or > 20) throw new ArgumentException("Invalid attempt limit");
        CalendarSchedule.Validate(schedule);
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
        var learned = await db.RunMeasurements.CountAsync(x => x.ScheduleId == id && (x.UnusualJson == null || x.Accepted), ct);
        return new(schedule, Upcoming(schedule), runs.Select(r =>
        {
            var job = r.JobId is { } j ? jobs.GetValueOrDefault(j) : null;
            var known = r.JobId is { } m ? measured.GetValueOrDefault(m) : null;
            return new ScheduleRunView(r.Id, r.DueUtc, r.Manual, r.Missed, r.CheckUtc, r.JobId,
                r.JobId is null ? "NotStarted" : job?.State.ToString() ?? "Expired", job?.FinishedUtc,
                r.JobId is { } key ? durations.GetValueOrDefault(key) : null, job?.ErrorCode,
                UsualRuns.Parse<Dictionary<string, double>>(known?.MeasuresJson), UsualRuns.Parse<string[]>(known?.UnusualJson), known?.Accepted ?? false);
        }).ToList(), learned);
    }

    private static List<DateTime> Upcoming(Schedule schedule)
    {
        var result = new List<DateTime>();
        if (!schedule.Enabled) return result;
        var next = schedule.NextUtc;
        while (result.Count < UpcomingCount)
        {
            result.Add(next);
            try { next = CalendarSchedule.Next(schedule, next); }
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
            MisfirePolicy = edit.MisfirePolicy, DeadlineSeconds = edit.DeadlineSeconds, MaxAttempts = edit.MaxAttempts ?? current.MaxAttempts, WatchUnusual = edit.WatchUnusual ?? current.WatchUnusual };
        Validate(updated);
        // Only a timing change moves the calendar; renaming a schedule must not postpone its next run.
        var retimed = current.Cron != updated.Cron || current.TimeZoneId != updated.TimeZoneId || (updated.Cron is null && current.IntervalSeconds != updated.IntervalSeconds);
        var next = CalendarSchedule.Next(updated, now);
        var query = db.Schedules.Where(x => x.Id == id && x.Revision == revision);
        // A timing-neutral edit leaves NextUtc out of the write: the scheduler may advance it at the same moment.
        var changed = await query.ExecuteUpdateAsync(s =>
        {
            s.SetProperty(x => x.Name, updated.Name).SetProperty(x => x.Payload, updated.Payload)
                .SetProperty(x => x.PackageId, updated.PackageId).SetProperty(x => x.PackageVersion, updated.PackageVersion)
                .SetProperty(x => x.IntervalSeconds, updated.IntervalSeconds).SetProperty(x => x.Cron, updated.Cron)
                .SetProperty(x => x.TimeZoneId, updated.TimeZoneId).SetProperty(x => x.MisfirePolicy, updated.MisfirePolicy)
                .SetProperty(x => x.DeadlineSeconds, updated.DeadlineSeconds).SetProperty(x => x.MaxAttempts, updated.MaxAttempts)
                .SetProperty(x => x.WatchUnusual, updated.WatchUnusual).SetProperty(x => x.Revision, x => x.Revision + 1);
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
            var next = enabled ? CalendarSchedule.Next(schedule, now) : schedule.NextUtc;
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
        if (!await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) return (ScheduleChange.Conflict, null);
        var job = new Job { CreatedUtc = now, Type = schedule.Type, Payload = schedule.Payload, PackageId = schedule.PackageId, PackageVersion = schedule.PackageVersion, MaxAttempts = schedule.MaxAttempts,
            IdempotencyKey = $"schedule:{id}:manual:{Guid.NewGuid():N}", AvailableUtc = now, PriorityUtc = now };
        db.Jobs.Add(job);
        db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = id, DueUtc = now, JobId = job.Id, Manual = true });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (ScheduleChange.Done, job.Id);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The schedule row goes first: it serializes with a dispatch that is about to add a run.
        if (await db.Schedules.Where(x => x.Id == id).ExecuteDeleteAsync(ct) == 0) return false;
        await db.ScheduleRuns.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await db.RunMeasurements.Where(x => x.ScheduleId == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return true;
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
