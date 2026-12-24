using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Runner.Engine;

public sealed record JobFilter(JobState? State = null, string? Type = null, string? Queue = null, string? ErrorCode = null, DateTimeOffset? From = null, DateTimeOffset? To = null)
{
    public bool Valid => (Type?.Length ?? 0) <= 120 && (Queue?.Length ?? 0) <= 64 && (ErrorCode?.Length ?? 0) <= 120 && (From is null || To is null || From <= To) &&
        (State is null || Enum.IsDefined(State.Value));

    public IQueryable<Job> Apply(IQueryable<Job> jobs)
    {
        if (State is { } state) jobs = jobs.Where(x => x.State == state);
        if (!string.IsNullOrEmpty(Type)) jobs = jobs.Where(x => x.Type == Type);
        if (!string.IsNullOrEmpty(Queue)) jobs = jobs.Where(x => x.Queue == Queue);
        if (!string.IsNullOrEmpty(ErrorCode)) jobs = jobs.Where(x => x.ErrorCode == ErrorCode);
        if (From is { } from) { var utc = from.UtcDateTime; jobs = jobs.Where(x => x.CreatedUtc >= utc); }
        if (To is { } to) { var utc = to.UtcDateTime; jobs = jobs.Where(x => x.CreatedUtc < utc); }
        return jobs;
    }
}

/// <summary>Jobs retried now, matching jobs still left, and matching queue deliveries that only the queue may requeue.</summary>
public sealed record BulkRetryResult(int Processed, int Remaining, int QueueDeliveries);

public sealed class BulkRetryService(IDbContextFactory<RunnerDb> factory, IOptions<RunnerOptions>? runner = null)
{
    public const int Batch = 1000;

    /// <summary>
    /// Retries matching DeadLetter or Cancelled jobs, oldest first, with the single-retry rules: attempts start over and a step
    /// whose parents have not succeeded becomes Blocked. One call handles at most <see cref="Batch"/> jobs within free capacity.
    /// </summary>
    public async Task<BulkRetryResult> RetryAsync(JobFilter filter, DateTime now, CancellationToken ct)
    {
        if (filter.State is not (JobState.DeadLetter or JobState.Cancelled)) throw new ArgumentException("Only DeadLetter or Cancelled jobs can be retried", nameof(filter));
        await using var db = await factory.CreateDbContextAsync(ct);
        var matching = filter.Apply(db.Jobs);
        // A topic delivery must take its session back before it runs again; the queue's own requeue does that.
        var retryable = matching.Where(x => x.IdempotencyKey == null || !x.IdempotencyKey.StartsWith("dbqueue:"));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        var take = Math.Min(Batch, await Admission.FreeCapacityAsync(db, runner?.Value.MaxPendingJobs ?? 100000, ct));
        var processed = 0;
        if (take > 0)
        {
            var ids = await retryable.OrderBy(x => x.CreatedUtc).ThenBy(x => x.Id).Select(x => x.Id).Take(take).ToArrayAsync(ct);
            var blocked = await db.JobDependencies.Where(d => ids.Contains(d.JobId) && db.Jobs.Any(p => p.Id == d.DependsOnJobId && p.State != JobState.Succeeded))
                .Select(d => d.JobId).Distinct().ToArrayAsync(ct);
            processed += await ResetAsync(db, filter.State.Value, blocked, JobState.Blocked, now, ct);
            processed += await ResetAsync(db, filter.State.Value, ids.Except(blocked).ToArray(), JobState.Pending, now, ct);
            await ScheduleService.FollowAgainAsync(db, ids, ct);
        }
        await tx.CommitAsync(ct);
        var remaining = await retryable.CountAsync(ct);
        return new(processed, remaining, await matching.CountAsync(ct) - remaining);
    }

    private static async Task<int> ResetAsync(RunnerDb db, JobState from, Guid[] ids, JobState to, DateTime now, CancellationToken ct) => ids.Length == 0 ? 0 :
        await db.Jobs.Where(x => ids.Contains(x.Id) && x.State == from)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, to).SetProperty(x => x.Attempts, 0).SetProperty(x => x.AvailableUtc, now)
                .SetProperty(x => x.FinishedUtc, (DateTime?)null).SetProperty(x => x.CancellationRequested, false)
                .SetProperty(x => x.ResultJson, (string?)null).SetProperty(x => x.ErrorCode, (string?)null), ct);
}
