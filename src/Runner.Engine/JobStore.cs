using Microsoft.EntityFrameworkCore;
using Runner.Contracts;
using Microsoft.Extensions.Options;
using Runner.Engine.Packaging;
using System.Runtime.CompilerServices;
namespace Runner.Engine;

public interface IJobStore
{
    Task<Job?> ClaimAsync(string worker, DateTime now, TimeSpan lease, CancellationToken ct);
    Task<bool> RenewAsync(Guid id, Guid token, DateTime now, TimeSpan lease, CancellationToken ct);
    Task<bool> CompleteAsync(Job job, DateTime now, string? errorCode, CancellationToken ct, string? resultJson = null);
}

/// <summary>All ownership changes use conditional SQL updates; no process-local locks are required.</summary>
public sealed class JobStore(IDbContextFactory<RunnerDb> factory, IOptions<PackageOptions>? packages = null, IOptions<RunnerOptions>? runner = null, AlertSignals? alerts = null, ClusterClock? clock = null,
    IEnumerable<IJobCompletionParticipant>? participants = null) : IJobStore
{
    private readonly IJobCompletionParticipant[] completionParticipants = participants?.ToArray() ?? [];
    private DateTime UtcNow => clock?.UtcNow ?? DateTime.UtcNow;
    private readonly bool packagesEnabled = packages?.Value.Enabled ?? true;
    public Task<Job?> ClaimAsync(string worker, DateTime now, TimeSpan lease, CancellationToken ct) =>
        ClaimCoreAsync(worker, now, lease, null, [], true, ct);

    public Task<Job?> ClaimForNodeAsync(NodeRegistry node, DateTime now, TimeSpan lease, CancellationToken ct) =>
        ClaimCoreAsync(node.Id, now, lease, node.Capabilities, node.CompatiblePackages, false, ct);

    /// <summary>Shares a bounded candidate read across free slots; each lease commits independently before yielding.</summary>
    public IAsyncEnumerable<Job> ClaimAvailableForNodeAsync(NodeRegistry node, int capacity, TimeSpan lease, CancellationToken ct) =>
        ClaimWindowAsync(node.Id, () => node.UtcNow, lease, node.Capabilities, node.CompatiblePackages, false, capacity, ct, () => !node.Draining);

    public sealed record BackgroundWork(bool Schedules, bool Workflows, bool Recovery, bool Deadlines = false, bool Files = false, bool Forecasts = false);

    /// <summary>One indexed existence probe replaces four empty background scans per scheduler cycle.</summary>
    public async Task<BackgroundWork> BackgroundWorkAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ClusterLeases.Where(x => x.Name == "scheduler").Select(_ => new BackgroundWork(
            db.Schedules.Any(x => x.Enabled && x.NextUtc <= now) || db.ScheduleRuns.Any(x => x.Waiting) ||
                db.ScheduleRuns.Any(x => x.Follow && !db.Jobs.Any(j => j.Id == x.JobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked))),
            db.Jobs.Any(x => x.State == JobState.Blocked && !x.CancellationRequested),
            db.Jobs.Any(x => x.State == JobState.Running && x.LeaseUntilUtc <= now &&
                (x.CancellationRequested || x.Attempts >= x.MaxAttempts)) ||
            db.Jobs.Any(x => x.CancellationRequested && (x.State == JobState.Pending || x.State == JobState.Blocked)),
            db.ScheduleRuns.Any(x => x.CheckUtc <= now), db.FileTriggers.Any(x => x.Enabled), db.ScheduleForecasts.Any(x => x.CheckUtc <= now)))
            .SingleAsync(ct);
    }

    private IQueryable<Job> Eligible(RunnerDb db, DateTime now, NodeCapabilities? capabilities, string[] compatible, string worker) =>
        db.Jobs.AsNoTracking().Where(x => !x.CancellationRequested && x.Attempts < x.MaxAttempts &&
            (capabilities == null || (db.WorkerNodes.Any(n => n.Id == worker && !n.DrainRequested) && capabilities.Handlers.Contains(x.Type) && capabilities.Queues.Contains(x.Queue) &&
                (x.PackageId == null || compatible.Contains(x.PackageId + "@" + x.PackageVersion)))) &&
            (x.PackageId == null || (packagesEnabled && db.PluginChannels.Any(p => p.PackageId == x.PackageId && p.Enabled &&
                (p.ExecutionMode == PluginExecutionMode.Parallel || p.ExecutionLeaseUtc == null || p.ExecutionLeaseUtc <= now) &&
                (p.MaxConcurrency == null || db.Jobs.Count(j => j.PackageId == p.PackageId && j.State == JobState.Running && j.LeaseUntilUtc > now) < p.MaxConcurrency)))) &&
            ((x.State == JobState.Pending && x.AvailableUtc <= now) || (x.State == JobState.Running && x.LeaseUntilUtc <= now)) &&
            (x.Resource == null || !db.Jobs.Any(j => j.Resource == x.Resource && j.Id != x.Id && j.State == JobState.Running && j.LeaseUntilUtc > now)) &&
            !db.MaintenanceWindows.Any(m => m.FromUtc <= now && m.ToUtc > now));

    private async Task<Job?> ClaimCoreAsync(string worker, DateTime now, TimeSpan lease, NodeCapabilities? capabilities,
        string[] compatible, bool finalize, CancellationToken ct)
    {
        await foreach (var job in ClaimWindowAsync(worker, () => now, lease, capabilities, compatible, finalize, 1, ct)) return job;
        return null;
    }

    private async IAsyncEnumerable<Job> ClaimWindowAsync(string worker, Func<DateTime> clockNow, TimeSpan lease, NodeCapabilities? capabilities,
        string[] compatible, bool finalize, int capacity, [EnumeratorCancellation] CancellationToken ct, Func<bool>? mayClaim = null)
    {
        if (capacity is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(capacity));
        var now = clockNow();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (finalize) await FinalizeExpiredAsync(db, now, false, ct);
        var ids = await Eligible(db, now, capabilities, compatible, worker).OrderBy(x => x.PriorityUtc).ThenBy(x => x.CreatedUtc).ThenBy(x => x.Id)
            .Select(x => x.Id).Take(64).ToListAsync(ct);
        if (ids.Count == 0) yield break;
        // Reuse one pooled connection only while filling this bounded window, never during idle waits.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var bodies = new Dictionary<Guid, Job>();
            var blockedPackages = new HashSet<string>(StringComparer.Ordinal); var busy = new HashSet<string>(StringComparer.Ordinal);
            var claimed = 0;
            var plain = PlainJobCommands.Supported(db);
            for (var index = 0; index < ids.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (mayClaim?.Invoke() == false) yield break;
                if (bodies.Count == 0)
                {
                    // Fetch bodies only for currently free slots (at most eight per read), not all
                    // 64 contention candidates. Large payloads must not scale with the search window.
                    var batch = ids.Skip(index).Take(Math.Min(8, capacity - claimed)).ToArray();
                    bodies = await db.Jobs.AsNoTracking().Where(x => batch.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
                }
                if (!bodies.Remove(ids[index], out var candidate)) continue;
                now = clockNow();
                if (candidate.PackageId is { } blockedId && blockedPackages.Contains(blockedId)) continue;
                if (candidate.Resource is { } used && busy.Contains(used)) continue;
                if (candidate.PackageId is null && candidate.Resource is null && plain)
                {
                    // Jobs without a package or shared resource have no row to lock: one fenced batch claims and journals atomically.
                    if (mayClaim?.Invoke() == false) yield break;
                    now = clockNow();
                    var fastToken = Guid.NewGuid();
                    if (!await PlainJobCommands.ClaimAsync(db, candidate, fastToken, worker, now, now + lease, capabilities is not null, ct)) continue;
                    var claimedJob = candidate;
                    claimedJob.State = JobState.Running; claimedJob.LeaseToken = fastToken; claimedJob.LeaseUntilUtc = now + lease;
                    claimedJob.ResultJson = null; claimedJob.Worker = worker; claimedJob.Attempts++;
                    yield return claimedJob;
                    if (++claimed >= capacity) yield break;
                    continue;
                }
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var id = candidate.Id;
                PluginChannel? channel = null;
                if (candidate.PackageId is { } packageId)
                {
                    if (await PackageConcurrency.LockAsync(db, packageId, ct) == 0) continue;
                    channel = await db.PluginChannels.AsNoTracking().SingleAsync(x => x.PackageId == packageId, ct);
                    if (!channel.Enabled || (channel.ExecutionMode == PluginExecutionMode.Sequential && channel.ExecutionLeaseUtc > now) ||
                        (channel.MaxConcurrency is { } limit && await db.Jobs.CountAsync(x => x.PackageId == packageId && x.State == JobState.Running && x.LeaseUntilUtc > now, ct) >= limit))
                    { blockedPackages.Add(packageId); continue; }
                }
                // After the channel, as in renewal. Everyone who wants the same resource waits here, then sees who has it.
                if (candidate.Resource is { } resource)
                {
                    if (await SharedResource.LockAsync(db, resource, ct) == 0) continue;
                    busy.Add(resource); // Whoever wins now, it is taken for the rest of this window.
                }
                var token = Guid.NewGuid();
                if (mayClaim?.Invoke() == false) yield break;
                now = clockNow(); // A contended channel lock must not consume the new job's lease budget.
                // The snapshot is only a hint. Recheck all placement/policy/ownership predicates in SQL,
                // including its attempt/state/token, before using the immutable job body from that read.
                var count = await Eligible(db, now, capabilities, compatible, worker).Where(x => x.Id == id &&
                        x.Attempts == candidate.Attempts && x.State == candidate.State && x.LeaseToken == candidate.LeaseToken)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, JobState.Running)
                        .SetProperty(x => x.LeaseToken, token).SetProperty(x => x.LeaseUntilUtc, now + lease)
                        .SetProperty(x => x.ResultJson, (string?)null).SetProperty(x => x.Worker, worker).SetProperty(x => x.Attempts, x => x.Attempts + 1), ct);
                if (count == 1)
                {
                    if (channel?.ExecutionMode == PluginExecutionMode.Sequential)
                        await db.PluginChannels.Where(x => x.PackageId == candidate.PackageId)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExecutionToken, token).SetProperty(x => x.ExecutionLeaseUtc, now + lease), ct);
                    var job = candidate;
                    if (job.State == JobState.Running && job.LeaseToken is { } abandoned)
                        await ExecutionJournal.FinishAttemptAsync(db, abandoned, now, "LeaseExpired", "lease_expired", ct);
                    job.State = JobState.Running; job.LeaseToken = token; job.LeaseUntilUtc = now + lease;
                    job.ResultJson = null; job.Worker = worker; job.Attempts++;
                    db.Attempts.Add(new ExecutionAttempt { Id = token, JobId = id, JobType = job.Type, Attempt = job.Attempts, Worker = worker, StartedUtc = now });
                    ExecutionJournal.AddLog(db, job, "Execution started", now);
                    await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
                    db.ChangeTracker.Clear();
                    yield return job;
                    if (++claimed >= capacity) yield break;
                    continue;
                }
                await transaction.RollbackAsync(ct);
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    public async Task<bool> RenewAsync(Guid id, Guid token, DateTime now, TimeSpan lease, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var found = await db.Jobs.Where(x => x.Id == id).Select(x => new { x.PackageId, x.Resource }).SingleOrDefaultAsync(ct); var (packageId, resource) = (found?.PackageId, found?.Resource);
        return await RenewCoreAsync(db, id, packageId, resource, token, now, lease, ct);
    }

    /// <summary>Renews with the claimed job's immutable package ID, skipping the lookup; package-free renewals are one fenced UPDATE.</summary>
    public async Task<bool> RenewAsync(Job job, DateTime now, TimeSpan lease, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await RenewCoreAsync(db, job.Id, job.PackageId, job.Resource, job.LeaseToken!.Value, now, lease, ct);
    }

    private static async Task<bool> RenewCoreAsync(RunnerDb db, Guid id, string? packageId, string? resource, Guid token, DateTime now, TimeSpan lease, CancellationToken ct)
    {
        if (packageId is null && resource is null)
            return await db.Jobs.Where(x => x.Id == id && x.PackageId == null && x.State == JobState.Running && x.LeaseToken == token &&
                    x.LeaseUntilUtc > now && !x.CancellationRequested)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntilUtc, now + lease), ct) == 1;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (packageId is not null)
        {
            await PackageConcurrency.LockAsync(db, packageId, ct);
            if (!await PackageConcurrency.OwnsLeaseAsync(db, packageId, token, now, ct)) return false;
        }
        if (resource is not null) await SharedResource.LockAsync(db, resource, ct);
        // The time was taken before the wait for the lock: somebody may have found the lease expired and taken the resource meanwhile.
        var renewed = await db.Jobs.Where(x => x.Id == id && x.State == JobState.Running && x.LeaseToken == token &&
                x.LeaseUntilUtc > now && !x.CancellationRequested &&
                (resource == null || !db.Jobs.Any(j => j.Resource == resource && j.Id != id && j.State == JobState.Running && j.LeaseUntilUtc > now)))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntilUtc, now + lease), ct) == 1;
        if (!renewed) return false;
        if (packageId is not null)
            await db.PluginChannels.Where(x => x.PackageId == packageId && x.ExecutionToken == token)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExecutionLeaseUtc, now + lease), ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CompleteAsync(Job job, DateTime now, string? errorCode, CancellationToken ct, string? resultJson = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var participating = completionParticipants.Where(x => x.HasWork(job)).ToArray();
        if (job.PackageId is null && participating.Length == 0 && PlainJobCommands.Supported(db))
        {
            var plainState = errorCode is null ? JobState.Succeeded : job.Attempts >= job.MaxAttempts ? JobState.DeadLetter : JobState.Pending;
            var plainDelay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(job.Attempts, 8))) + Random.Shared.NextDouble() * 3);
            var plainOutcome = plainState == JobState.Pending ? "RetryScheduled" : plainState.ToString();
            var done = await PlainJobCommands.CompleteAsync(db, job, plainState, errorCode, errorCode == null ? resultJson : null, now, now + plainDelay,
                plainOutcome, errorCode is null ? "Information" : "Error", errorCode is null ? "Execution succeeded" : $"Execution {plainOutcome}: {errorCode}",
                plainState == JobState.DeadLetter, ct);
            if (done && plainState == JobState.DeadLetter) alerts?.Pulse();
            return done;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (job.PackageId is not null)
        {
            await PackageConcurrency.LockAsync(db, job.PackageId, ct);
            if (!await PackageConcurrency.OwnsLeaseAsync(db, job.PackageId, job.LeaseToken!.Value, now, ct)) return false;
        }
        var state = errorCode is null ? JobState.Succeeded : job.Attempts >= job.MaxAttempts ? JobState.DeadLetter : JobState.Pending;
        var delay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(job.Attempts, 8))) + Random.Shared.NextDouble() * 3);
        var completed = await db.Jobs.Where(x => x.Id == job.Id && x.State == JobState.Running &&
                x.LeaseToken == job.LeaseToken && x.LeaseUntilUtc > now && !x.CancellationRequested)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.ErrorCode, errorCode)
                .SetProperty(x => x.ResultJson, errorCode == null ? resultJson : null).SetProperty(x => x.AvailableUtc, now + delay)
                .SetProperty(x => x.FinishedUtc, state == JobState.Pending ? (DateTime?)null : now)
                .SetProperty(x => x.LeaseToken, (Guid?)null).SetProperty(x => x.LeaseUntilUtc, (DateTime?)null), ct) == 1;
        if (!completed) return false;
        if (job.PackageId is not null) await PackageConcurrency.ReleaseAsync(db, job.PackageId, job.LeaseToken, ct);
        foreach (var participant in participating) await participant.OnCompletingAsync(db, job, state, now, ct);
        var outcome = state == JobState.Pending ? "RetryScheduled" : state.ToString();
        await ExecutionJournal.FinishAttemptAsync(db, job.LeaseToken!.Value, now, outcome, errorCode, ct);
        ExecutionJournal.AddLog(db, job, errorCode is null ? "Execution succeeded" : $"Execution {outcome}: {errorCode}", now, errorCode is null ? "Information" : "Error");
        if (state == JobState.DeadLetter) ExecutionJournal.AddAlert(db, job, now, errorCode ?? "handler_failed");
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (db.ChangeTracker.Entries<JobAlert>().Any()) alerts?.Pulse();
        return true;
    }

    /// <summary>
    /// Lease-fenced end of an attempt that waits: the job returns to Pending until <paramref name="resumeAtUtc"/>, the attempt is
    /// given back, checkpoints stay, and there is no error or alert. Work staged by the attempt is dropped (participants see
    /// Pending), because the handler stages it again when it resumes. A wake that arrived meanwhile makes the job due at once.
    /// </summary>
    public async Task<bool> SuspendAsync(Job job, DateTime now, DateTime resumeAtUtc, string step, CancellationToken ct)
    {
        var resumeAt = DateTime.SpecifyKind(resumeAtUtc > now ? resumeAtUtc : now, DateTimeKind.Utc);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (job.PackageId is not null)
        {
            await PackageConcurrency.LockAsync(db, job.PackageId, ct);
            if (!await PackageConcurrency.OwnsLeaseAsync(db, job.PackageId, job.LeaseToken!.Value, now, ct)) return false;
        }
        var suspended = await db.Jobs.Where(x => x.Id == job.Id && x.State == JobState.Running &&
                x.LeaseToken == job.LeaseToken && x.LeaseUntilUtc > now && !x.CancellationRequested)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, JobState.Pending).SetProperty(x => x.ErrorCode, (string?)null)
                .SetProperty(x => x.Attempts, x => x.Attempts > 0 ? x.Attempts - 1 : 0)
                .SetProperty(x => x.AvailableUtc, x => x.WakeRequested ? now : resumeAt).SetProperty(x => x.WakeRequested, false)
                .SetProperty(x => x.LeaseToken, (Guid?)null).SetProperty(x => x.LeaseUntilUtc, (DateTime?)null), ct) == 1;
        if (!suspended) return false;
        if (job.PackageId is not null) await PackageConcurrency.ReleaseAsync(db, job.PackageId, job.LeaseToken, ct);
        foreach (var participant in completionParticipants.Where(x => x.HasWork(job))) await participant.OnCompletingAsync(db, job, JobState.Pending, now, ct);
        await ExecutionJournal.FinishAttemptAsync(db, job.LeaseToken!.Value, now, "Suspended", null, ct);
        ExecutionJournal.AddLog(db, job, $"Suspended until {resumeAt:yyyy-MM-dd HH:mm:ss} UTC at \"{step}\"", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Makes a suspended job due now. A running job is flagged instead, so a wake that races with its suspend is not lost.
    /// Call inside the transaction that commits the reason for the wake. Returns 0 when the job is neither waiting nor running.
    /// </summary>
    public static Task<int> WakeAsync(RunnerDb db, Guid jobId, DateTime now, CancellationToken ct) =>
        db.Jobs.Where(x => x.Id == jobId && (x.State == JobState.Pending || x.State == JobState.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.AvailableUtc, x => x.State == JobState.Pending && x.AvailableUtc > now ? now : x.AvailableUtc)
                .SetProperty(x => x.WakeRequested, x => x.State == JobState.Running), ct);

    public async Task<int> DispatchSchedulesAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Everything stays due; afterwards the missed-run policy of each schedule decides.
        if (await MaintenanceService.ActiveAsync(db, now, ct)) return 0;
        // A schedule that waits for its previous run stays due and is left out here, so it cannot hold back others.
        var due = await db.Schedules.AsNoTracking().Where(x => x.Enabled && x.NextUtc <= now && (x.PackageId == null || (packagesEnabled && db.PluginChannels.Any(p => p.PackageId == x.PackageId && p.Enabled))) &&
            !((x.OverlapPolicy == OverlapPolicies.Wait || (x.OverlapPolicy == OverlapPolicies.Skip && db.ScheduleRuns.Any(r => r.JobId == x.LastJobId && r.Day != null))) && db.Jobs.Any(j => j.Id == x.LastJobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked)))).OrderBy(x => x.NextUtc).Take(50).ToListAsync(ct);
        var calendars = new Dictionary<string, WorkCalendar?>();
        // Read after the schedules: a calendar change also raises the revision of its schedules, so an old pair never matches below.
        foreach (var name in due.Select(x => x.HolidayCalendar).OfType<string>().Distinct())
            calendars[name] = await db.HolidayCalendars.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct) is { } record ? WorkCalendar.From(record) : null;
        int count = 0;
        foreach (var schedule in due)
        {
            var calendar = schedule.HolidayCalendar is null ? null : calendars[schedule.HolidayCalendar];
            DateTime next;
            try { next = CalendarSchedule.Next(schedule, schedule.MisfirePolicy == "CatchUp" ? schedule.NextUtc : now, calendar); }
            catch (ArgumentException) { continue; } // No future occurrence: it stays visibly overdue and must not stop the other schedules.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // The day may have become a day off after this occurrence was planned.
            var dayOff = calendar is not null && !calendar.Works(CalendarSchedule.LocalDate(schedule.NextUtc, TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId)));
            var emit = !dayOff && (schedule.MisfirePolicy != "Skip" || now - schedule.NextUtc <= TimeSpan.FromSeconds(60));
            await Admission.LockAsync(db, ct);
            var overlapped = emit && schedule.OverlapPolicy != OverlapPolicies.Allow && await ScheduleService.PreviousRunActiveAsync(db, schedule.Id, ct);
            // Days that run again, files and follow-ups must not cost a schedule its own occurrence, so that one waits instead of being left out.
            if (overlapped && (schedule.OverlapPolicy == OverlapPolicies.Wait || await ScheduleService.WaitingRunActiveAsync(db, schedule.Id, ct))) continue;
            emit &= !overlapped;
            if (emit && !await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) continue;
            var job = !emit ? null : new Job { CreatedUtc = now, Type = schedule.Type, Payload = RunDates.Any(schedule.Payload) ? RunDates.Resolve(schedule.Payload, RunDates.DayOf(schedule, now, calendar), calendar) : schedule.Payload, PackageId = schedule.PackageId, PackageVersion = schedule.PackageVersion, MaxAttempts = schedule.MaxAttempts, Resource = schedule.Resource,
                IdempotencyKey = $"schedule:{schedule.Id}:{schedule.NextUtc.Ticks}", AvailableUtc = now, PriorityUtc = now };
            var newest = job?.Id;
            if (await db.Schedules.Where(x => x.Id == schedule.Id && x.Enabled && x.NextUtc == schedule.NextUtc && x.Revision == schedule.Revision &&
                (x.PackageId == null || (packagesEnabled && db.PluginChannels.Any(p => p.PackageId == x.PackageId && p.Enabled))))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextUtc, next).SetProperty(x => x.LastJobId, x => newest ?? x.LastJobId), ct) == 1)
            {
                if (job is not null) { db.Jobs.Add(job); count++; }
                // The deadline check may already have recorded (and alerted) this occurrence while it could not be dispatched.
                if (await db.ScheduleRuns.Where(x => x.ScheduleId == schedule.Id && x.DueUtc == schedule.NextUtc && !x.Manual)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.JobId, job == null ? (Guid?)null : job.Id).SetProperty(x => x.Overlapped, overlapped).SetProperty(x => x.Follow, job != null && schedule.HasFollowUp), ct) == 0 && !dayOff)
                    // An occurrence left out on purpose has no deadline of its own: the run that is still going has one.
                    db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = schedule.Id, DueUtc = schedule.NextUtc, JobId = job?.Id, Overlapped = overlapped, Follow = job is not null && schedule.HasFollowUp,
                        CheckUtc = schedule.DeadlineSeconds is { } deadline && !overlapped ? schedule.NextUtc.AddSeconds(deadline) : null });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        await FollowAsync(db, now, ct);
        return count + await DispatchWaitingAsync(db, now, ct);
    }

    /// <summary>
    /// Decides once for every ended run what follows it. The mark on the run and the waiting run of the next schedule change
    /// together, so a crash neither loses nor repeats a follow-up. It covers runs that ended with a lost worker as well.
    /// </summary>
    private static async Task FollowAsync(RunnerDb db, DateTime now, CancellationToken ct)
    {
        var ended = await db.ScheduleRuns.AsNoTracking().Where(x => x.Follow && !db.Jobs.Any(j => j.Id == x.JobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked)))
            .OrderBy(x => x.DueUtc).ThenBy(x => x.Id).Take(50).ToListAsync(ct);
        foreach (var run in ended)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Admission.LockAsync(db, ct); // Orders this with a retry, which makes the job unfinished again.
            var job = await db.Jobs.AsNoTracking().Where(x => x.Id == run.JobId).Select(x => new { x.State, x.CreatedUtc }).SingleOrDefaultAsync(ct);
            if (job?.State is JobState.Pending or JobState.Running or JobState.Blocked ||
                await db.ScheduleRuns.Where(x => x.Id == run.Id && x.Follow).ExecuteUpdateAsync(s => s.SetProperty(x => x.Follow, false), ct) == 0) continue;
            var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == run.ScheduleId, ct);
            // A cancelled run is neither a success nor a failure.
            var next = job?.State switch { JobState.Succeeded => schedule?.OnSuccessId, JobState.DeadLetter => schedule?.OnFailureId, _ => null };
            if (next is { } id && await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) is { } target)
            {
                // One waiting follow-up is enough for a schedule that never runs twice at once.
                var overlapped = target.OverlapPolicy != OverlapPolicies.Allow && (await db.ScheduleRuns.AnyAsync(x => x.ScheduleId == id && x.Waiting && x.Cause == RunCauses.After, ct) ||
                    (target.OverlapPolicy == OverlapPolicies.Skip && await ScheduleService.PreviousRunActiveAsync(db, id, ct)));
                var followUp = db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = id, DueUtc = FileTriggerService.RunTime(now), Manual = true, Cause = RunCauses.After, CauseId = run.ScheduleId, InputFile = run.InputFile, InputFiles = run.InputFiles,
                    Day = await ScheduleService.DayOfRunAsync(db, schedule!, run, job!.CreatedUtc, ct), Waiting = !overlapped, Overlapped = overlapped });
                await db.SaveChangesAsync(ct); followUp.State = EntityState.Detached;
            }
            await tx.CommitAsync(ct);
        }
    }

    /// <summary>
    /// Starts runs that wait for their turn: the days of a range, arrived files and follow-ups. One runs at a time per schedule,
    /// oldest first; files and follow-ups of a schedule that may overlap start at once.
    /// </summary>
    private async Task<int> DispatchWaitingAsync(RunnerDb db, DateTime now, CancellationToken ct)
    {
        var due = await db.ScheduleRuns.AsNoTracking().Where(x => x.Waiting && ((x.Cause != null && db.Schedules.Any(s => s.Id == x.ScheduleId && s.OverlapPolicy == OverlapPolicies.Allow)) ||
                (!db.ScheduleRuns.Any(r => r.ScheduleId == x.ScheduleId && r.Waiting && r.DueUtc < x.DueUtc) &&
                !db.ScheduleRuns.Any(r => r.ScheduleId == x.ScheduleId && r.Day != null && db.Jobs.Any(j => j.Id == r.JobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked))) &&
                !db.Schedules.Any(s => s.Id == x.ScheduleId && s.OverlapPolicy != OverlapPolicies.Allow && db.Jobs.Any(j => j.Id == s.LastJobId && (j.State == JobState.Pending || j.State == JobState.Running || j.State == JobState.Blocked))))))
            .OrderBy(x => x.DueUtc).ThenBy(x => x.Id).Take(50).ToListAsync(ct);
        var count = 0;
        foreach (var run in due)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Admission.LockAsync(db, ct);
            var schedule = await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == run.ScheduleId, ct);
            var together = run.Cause is not null && schedule?.OverlapPolicy == OverlapPolicies.Allow;
            if (schedule is null || (!together && await ScheduleService.WaitingRunActiveAsync(db, schedule.Id, ct)) ||
                (schedule.OverlapPolicy != OverlapPolicies.Allow && await ScheduleService.PreviousRunActiveAsync(db, schedule.Id, ct))) continue;
            // A follow-up that needs a file, but the run before it had none: it is shown as not started.
            if (run.InputFile is null && RunFiles.Any(schedule.Payload))
            {
                await db.ScheduleRuns.Where(x => x.Id == run.Id && x.Waiting).ExecuteUpdateAsync(s => s.SetProperty(x => x.Waiting, false), ct);
                await tx.CommitAsync(ct); continue;
            }
            if (!await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) continue;
            var job = await ScheduleService.JobForAsync(db, schedule, run.Day!.Value, $"schedule:{schedule.Id}:day:{run.Id:N}", now, ct, run.InputFile, run.InputFiles);
            DateTime? check = run.Cause is not null && schedule.DeadlineSeconds is { } deadline ? now.AddSeconds(deadline) : null; var follow = run.Cause is not null && schedule.HasFollowUp;
            // The schedule row first, like a deletion. A range that was stopped meanwhile has no row left to start.
            if (await db.Schedules.Where(x => x.Id == schedule.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastJobId, job.Id), ct) == 0 ||
                await db.ScheduleRuns.Where(x => x.Id == run.Id && x.Waiting).ExecuteUpdateAsync(s => s.SetProperty(x => x.JobId, job.Id).SetProperty(x => x.Waiting, false)
                    .SetProperty(x => x.CheckUtc, check).SetProperty(x => x.Follow, follow), ct) == 0) continue;
            db.Jobs.Add(job); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); count++;
        }
        return count;
    }

    public async Task<bool> MaintainAsync(DateTime now, int retentionDays, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await FinalizeExpiredAsync(db, now, true, ct);
        await FinalizeExpiredAsync(db, now, false, ct);
        var cutoff = now.AddDays(-retentionDays);
        var logs = await db.JobLogs.Where(x => x.TimestampUtc < cutoff).OrderBy(x => x.TimestampUtc).Select(x => x.Id).Take(1000).ToArrayAsync(ct);
        await db.JobLogs.Where(x => logs.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var attempts = await db.Attempts.Where(x => x.FinishedUtc < cutoff).OrderBy(x => x.FinishedUtc).Select(x => x.Id).Take(1000).ToArrayAsync(ct);
        await db.Attempts.Where(x => attempts.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var alerts = await db.Alerts.Where(x => x.CreatedUtc < cutoff && x.Acknowledged && (x.DeliveryState == "Delivered" || x.DeliveryState == "Parked")).OrderBy(x => x.CreatedUtc).Select(x => x.Id).Take(1000).ToArrayAsync(ct);
        await db.Alerts.Where(x => alerts.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var deliveries = await db.AlertDeliveries.Where(x => x.CreatedUtc < cutoff && x.State != AlertDelivery.Pending && x.State != AlertDelivery.Sending).OrderBy(x => x.CreatedUtc).Select(x => x.Id).Take(1000).ToArrayAsync(ct);
        await db.AlertDeliveries.Where(x => deliveries.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var jobs = await db.Jobs.Where(x => x.WorkflowId == null && x.FinishedUtc < cutoff && (x.State == JobState.Succeeded || x.State == JobState.Cancelled))
            .OrderBy(x => x.FinishedUtc).Select(x => x.Id).Take(1000).ToArrayAsync(ct);
        await db.Checkpoints.Where(x => jobs.Contains(x.JobId)).ExecuteDeleteAsync(ct);
        // Trials wait for the run they repeat; no workflow has rows with these jobs.
        await db.JobDependencies.Where(x => jobs.Contains(x.JobId) || jobs.Contains(x.DependsOnJobId)).ExecuteDeleteAsync(ct);
        await db.Jobs.Where(x => jobs.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var runs = await db.ScheduleRuns.Where(x => x.DueUtc < cutoff && x.CheckUtc == null && !x.Waiting && !x.Follow).OrderBy(x => x.DueUtc).Select(x => x.Id).Take(1000).ToArrayAsync(ct);
        await db.ScheduleRuns.Where(x => runs.Contains(x.Id)).ExecuteDeleteAsync(ct);
        await PruneMeasurementsAsync(db, ct);
        await db.MaintenanceWindows.Where(x => x.ToUtc < cutoff).ExecuteDeleteAsync(ct);
        await db.FileArrivals.Where(x => x.GoneUtc < cutoff).ExecuteDeleteAsync(ct);
        await db.RunDifferences.Where(x => x.FinishedUtc < cutoff).ExecuteDeleteAsync(ct);
        await db.ScheduleFailures.Where(x => x.FailedUtc < now.AddDays(-ScheduleFailure.KeptDays) || !db.Schedules.Any(s => s.Id == x.ScheduleId)).ExecuteDeleteAsync(ct);
        await db.SharedResources.Where(x => !db.Jobs.Any(j => j.Resource == x.Name) && !db.Schedules.Any(s => s.Resource == x.Name)).ExecuteDeleteAsync(ct);
        await db.RunBaselines.Where(x => !db.Schedules.Any(s => s.Id == x.ScheduleId)).ExecuteDeleteAsync(ct);
        return logs.Length == 1000 || attempts.Length == 1000 || alerts.Length == 1000 || deliveries.Length == 1000 || jobs.Length == 1000 || runs.Length == 1000;
    }
    public async Task WriteLogAsync(Job job, string level, string message, CancellationToken ct)
    {
        if (level is not ("Information" or "Warning" or "Error")) throw new ArgumentException("Invalid log level");
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (job.PackageId is not null)
        {
            await PackageConcurrency.LockAsync(db, job.PackageId, ct);
            if (!await PackageConcurrency.OwnsLeaseAsync(db, job.PackageId, job.LeaseToken!.Value, UtcNow, ct))
                throw new OperationCanceledException("Plugin lease is no longer owned");
        }
        // A conditional no-op update serializes this write with ownership changes and fences stale writers.
        var owned = await db.Jobs.Where(x => x.Id == job.Id && x.State == JobState.Running && x.LeaseToken == job.LeaseToken &&
            x.LeaseUntilUtc > UtcNow && !x.CancellationRequested)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Worker, x => x.Worker), ct);
        if (owned != 1) throw new OperationCanceledException("Job lease is no longer owned");
        // Bound business log volume per attempt. Lifecycle entries remain independent.
        if (await db.JobLogs.CountAsync(x => x.LeaseToken == job.LeaseToken, ct) >= 200) return;
        ExecutionJournal.AddLog(db, job, message, UtcNow, level);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
    }

    public const int MaxCheckpointKeyLength = 400, MaxCheckpointBytes = 256 * 1024, MaxCheckpointsPerJob = 100000;

    /// <summary>Loads every checkpoint the job's earlier attempts committed. Reads need no lease: values are immutable.</summary>
    public async Task<IReadOnlyDictionary<string, string>> LoadCheckpointsAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Checkpoints.AsNoTracking().Where(x => x.JobId == jobId).Take(MaxCheckpointsPerJob)
            .ToDictionaryAsync(x => x.Key, x => x.ValueJson, StringComparer.Ordinal, ct);
    }

    /// <summary>
    /// Commits one checkpoint only while this attempt still owns a valid lease (same fencing as job logs). The first
    /// committed value for a key wins; a concurrent stale writer cannot overwrite it.
    /// </summary>
    public async Task SaveCheckpointAsync(Job job, string key, string valueJson, CancellationToken ct)
    {
        if (key.Length is 0 or > MaxCheckpointKeyLength) throw new ArgumentException("Checkpoint key must be 1–400 characters", nameof(key));
        if (System.Text.Encoding.UTF8.GetByteCount(valueJson) > MaxCheckpointBytes) throw new ArgumentException("Checkpoint value exceeds 256 KiB", nameof(valueJson));
        using (System.Text.Json.JsonDocument.Parse(valueJson)) { }
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EnsureLeaseAsync(db, job, UtcNow, ct);
        if (await db.Checkpoints.AnyAsync(x => x.JobId == job.Id && x.Key == key, ct)) return;
        db.Checkpoints.Add(new JobCheckpoint { JobId = job.Id, Key = key, ValueJson = valueJson, LeaseToken = job.LeaseToken!.Value, CreatedUtc = UtcNow });
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Inside the caller's transaction: locks the attempt's job row (and its plugin channel) and proves this attempt still
    /// owns a valid lease, so writes made in the same transaction are fenced. Throws <see cref="OperationCanceledException"/> otherwise.
    /// </summary>
    public static async Task EnsureLeaseAsync(RunnerDb db, Job job, DateTime now, CancellationToken ct)
    {
        if (job.PackageId is not null)
        {
            await PackageConcurrency.LockAsync(db, job.PackageId, ct);
            if (!await PackageConcurrency.OwnsLeaseAsync(db, job.PackageId, job.LeaseToken!.Value, now, ct))
                throw new OperationCanceledException("Plugin lease is no longer owned");
        }
        var owned = await db.Jobs.Where(x => x.Id == job.Id && x.State == JobState.Running && x.LeaseToken == job.LeaseToken &&
            x.LeaseUntilUtc > now && !x.CancellationRequested)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Worker, x => x.Worker), ct);
        if (owned != 1) throw new OperationCanceledException("Job lease is no longer owned");
    }

    /// <summary>Usual behaviour is learned from the newest runs, however old they are; the rest is removed here rather than while a job completes.</summary>
    private static async Task PruneMeasurementsAsync(RunnerDb db, CancellationToken ct)
    {
        await db.RunMeasurements.Where(x => !db.Schedules.Any(s => s.Id == x.ScheduleId)).ExecuteDeleteAsync(ct);
        var large = await db.RunMeasurements.GroupBy(x => x.ScheduleId).Where(g => g.Count() > UsualRuns.Kept + 50).Select(g => g.Key).Take(100).ToListAsync(ct);
        foreach (var id in large)
        {
            var oldest = await db.RunMeasurements.Where(x => x.ScheduleId == id).OrderByDescending(x => x.FinishedUtc).Select(x => x.FinishedUtc).Skip(UsualRuns.Kept - 1).FirstAsync(ct);
            await db.RunMeasurements.Where(x => x.ScheduleId == id && x.FinishedUtc < oldest).ExecuteDeleteAsync(ct);
        }
    }

    public async Task RecoverAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await FinalizeExpiredAsync(db, now, false, ct);
        await FinalizeExpiredAsync(db, now, true, ct);
    }

    private static async Task FinalizeExpiredAsync(RunnerDb db, DateTime now, bool cancellation, CancellationToken ct)
    {
        var candidates = await db.Jobs.AsNoTracking().Where(x => cancellation
            ? x.CancellationRequested && ((x.State == JobState.Pending || x.State == JobState.Blocked) || (x.State == JobState.Running && x.LeaseUntilUtc <= now))
            : !x.CancellationRequested && x.State == JobState.Running && x.LeaseUntilUtc <= now && x.Attempts >= x.MaxAttempts)
            .OrderBy(x => x.CreatedUtc).Take(100).ToListAsync(ct);
        foreach (var job in candidates)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (job.PackageId is not null) await PackageConcurrency.LockAsync(db, job.PackageId, ct);
            var state = cancellation ? JobState.Cancelled : JobState.DeadLetter;
            var error = cancellation ? "cancelled" : "lease_expired";
            var count = await db.Jobs.Where(x => x.Id == job.Id && x.State == job.State && x.LeaseToken == job.LeaseToken &&
                x.CancellationRequested == cancellation && (x.State == JobState.Pending || x.State == JobState.Blocked || x.LeaseUntilUtc <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.FinishedUtc, now)
                    .SetProperty(x => x.ErrorCode, error).SetProperty(x => x.LeaseToken, (Guid?)null).SetProperty(x => x.LeaseUntilUtc, (DateTime?)null), ct);
            if (count == 1)
            {
                if (job.PackageId is not null) await PackageConcurrency.ReleaseAsync(db, job.PackageId, job.LeaseToken, ct);
                if (job.LeaseToken is { } token) await ExecutionJournal.FinishAttemptAsync(db, token, now, state.ToString(), error, ct);
                ExecutionJournal.AddLog(db, job, $"Execution {state}: {error}", now, cancellation ? "Warning" : "Error");
                if (!cancellation) ExecutionJournal.AddAlert(db, job, now, error);
                await db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
    }

}
