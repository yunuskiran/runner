using System.Text;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>A locked session. Pass <see cref="SessionLock"/> to receive, state and renew calls.</summary>
public sealed record AcceptedSession(string SessionId, string SessionLock, DateTime LockedUntilUtc, int LockSeconds);

/// <summary>
/// Session locks for session-enabled queues: one consumer per session at a time, messages in send order. Locks are DB rows
/// fenced by token, expiry and the owner's job lease; session state written by an attempt persists only if it succeeds.
/// </summary>
public sealed class DbQueueSessions(IDbContextFactory<RunnerDb> factory, DbQueueWork work, ClusterClock? clock = null)
{
    public const int MaxStateBytes = 64 * 1024;
    private DateTime UtcNow => clock?.UtcNow ?? DateTime.UtcNow;

    /// <summary>Locks the named session, or (when <paramref name="sessionId"/> is null) the free session with the oldest message. Null when none is free.</summary>
    public async Task<AcceptedSession?> AcceptAsync(HostCall call, string queueName, string? sessionId, CancellationToken ct)
    {
        if (sessionId is { Length: 0 or > DbQueueLimits.MaxIdLength }) throw DbQueueLimits.Error("dbqueue_invalid_request");
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await DbQueueReceiver.LoadQueueAsync(db, queueName, ct);
        if (queue.Kind != DbQueueKinds.Queue) throw DbQueueLimits.Error("dbqueue_wrong_kind");
        if (!queue.RequiresSession) throw DbQueueLimits.Error("dbqueue_session_not_enabled");
        var candidates = sessionId is not null ? [sessionId] : await db.Set<DbQueueMessage>().AsNoTracking()
            .Where(x => x.QueueName == queue.Name && x.SubscriptionId == null && x.State == DbQueueStates.Ready && x.VisibleUtc <= UtcNow && x.SessionId != null)
            .GroupBy(x => x.SessionId!).Select(g => new { Id = g.Key, First = g.Min(x => x.SequenceNumber) })
            .OrderBy(x => x.First).Take(20).Select(x => x.Id).ToListAsync(ct);
        foreach (var candidate in candidates)
            if (await TryLockAsync(queue, candidate, call.Job, ct) is { } accepted) return accepted;
        return null;
    }

    private async Task<AcceptedSession?> TryLockAsync(DbQueueEntity queue, string sessionId, Job job, CancellationToken ct)
    {
        await EnsureRowAsync(queue.Name, sessionId, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow; var token = Guid.NewGuid(); var until = now.AddSeconds(queue.LockSeconds);
        await JobStore.EnsureLeaseAsync(db, job, now, ct);
        var locked = await db.Set<DbQueueSessionRow>()
            .Where(x => x.QueueName == queue.Name && x.SubscriptionId == "" && x.SessionId == sessionId &&
                (x.LockToken == null || x.LockedUntilUtc <= now || !db.Jobs.Any(j => j.Id == x.LockOwnerJobId &&
                    j.LeaseToken == x.LockOwnerLeaseToken && j.State == JobState.Running && j.LeaseUntilUtc > now)))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LockToken, token).SetProperty(x => x.LockedUntilUtc, until)
                .SetProperty(x => x.LockOwnerJobId, job.Id).SetProperty(x => x.LockOwnerLeaseToken, job.LeaseToken)
                .SetProperty(x => x.PendingStateJson, (string?)null).SetProperty(x => x.PendingStateLeaseToken, (Guid?)null)
                .SetProperty(x => x.UpdatedUtc, now), ct);
        if (locked != 1) return null;
        // Takeover: a previous owner's message locks return to the queue now, so the new owner resumes in send order and the
        // old owner's settlements no longer apply (its later complete reports dbqueue_lock_lost).
        await DbQueueReceiver.Release(db.Set<DbQueueMessage>().Where(x => x.QueueName == queue.Name && x.SubscriptionId == null && x.SessionId == sessionId &&
            x.State == DbQueueStates.Locked && x.LockOwnerLeaseToken != job.LeaseToken), ct);
        work.Mark(job.LeaseToken!.Value);
        await transaction.CommitAsync(ct);
        return new AcceptedSession(sessionId, token.ToString("N"), until, queue.LockSeconds);
    }

    /// <summary>Creates the session row outside the lock transaction; a concurrent creator winning the race is fine.</summary>
    private async Task EnsureRowAsync(string queue, string sessionId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.Set<DbQueueSessionRow>().AnyAsync(x => x.QueueName == queue && x.SubscriptionId == "" && x.SessionId == sessionId, ct)) return;
        db.Add(new DbQueueSessionRow { QueueName = queue, SubscriptionId = "", SessionId = sessionId, UpdatedUtc = UtcNow });
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
    }

    public async Task<string?> GetStateAsync(HostCall call, string queue, string sessionLock, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await Owned(db, queue, sessionLock, call.Job, UtcNow).AsNoTracking().SingleOrDefaultAsync(ct) ?? throw DbQueueLimits.Error("dbqueue_session_lock_lost");
        return row.PendingStateLeaseToken == call.Job.LeaseToken ? row.PendingStateJson : row.StateJson;
    }

    /// <summary>Records new session state for this attempt; it replaces the stored state only if the attempt succeeds.</summary>
    public async Task SetStateAsync(HostCall call, string queue, string sessionLock, string? stateJson, CancellationToken ct)
    {
        if (stateJson is not null && Encoding.UTF8.GetByteCount(stateJson) > MaxStateBytes) throw DbQueueLimits.Error("dbqueue_state_too_large");
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow;
        await JobStore.EnsureLeaseAsync(db, call.Job, now, ct);
        if (await Owned(db, queue, sessionLock, call.Job, now).ExecuteUpdateAsync(s => s.SetProperty(x => x.PendingStateJson, stateJson)
                .SetProperty(x => x.PendingStateLeaseToken, call.Job.LeaseToken).SetProperty(x => x.UpdatedUtc, now), ct) != 1)
            throw DbQueueLimits.Error("dbqueue_session_lock_lost");
        await transaction.CommitAsync(ct);
    }

    public async Task<DateTime> RenewLockAsync(HostCall call, string queueName, string sessionLock, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await DbQueueReceiver.LoadQueueAsync(db, queueName, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow; var until = now.AddSeconds(queue.LockSeconds);
        await JobStore.EnsureLeaseAsync(db, call.Job, now, ct);
        if (await Owned(db, queueName, sessionLock, call.Job, now).ExecuteUpdateAsync(s => s.SetProperty(x => x.LockedUntilUtc, until), ct) != 1)
            throw DbQueueLimits.Error("dbqueue_session_lock_lost");
        await transaction.CommitAsync(ct);
        return until;
    }

    private static IQueryable<DbQueueSessionRow> Owned(RunnerDb db, string queue, string sessionLock, Job job, DateTime now)
    {
        if (!Guid.TryParseExact(sessionLock ?? "", "N", out var token)) throw DbQueueLimits.Error("dbqueue_session_lock_lost");
        return db.Set<DbQueueSessionRow>().Where(x => x.QueueName == queue && x.SubscriptionId == "" && x.LockToken == token &&
            x.LockOwnerLeaseToken == job.LeaseToken && x.LockedUntilUtc > now);
    }

    /// <summary>
    /// Inside the receive transaction: touches the owned session row, holding its row lock until commit, so a takeover
    /// (which updates the same row and then releases the old owner's message locks) cannot interleave with this receive.
    /// </summary>
    internal static async Task<string> HoldSessionAsync(RunnerDb db, string queue, string sessionLock, Job job, DateTime now, CancellationToken ct)
    {
        if (await Owned(db, queue, sessionLock, job, now).ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedUtc, now), ct) != 1)
            throw DbQueueLimits.Error("dbqueue_session_lock_lost");
        return await Owned(db, queue, sessionLock, job, now).Select(x => x.SessionId).SingleAsync(ct);
    }

    /// <summary>In the completion transaction: keep pending state on success, then release every session lock of the attempt.</summary>
    internal static async Task CompleteSessionsAsync(RunnerDb db, Job job, bool succeeded, DateTime now, CancellationToken ct)
    {
        // Pending state is written only by the lock owner, so both kinds of row are found through the indexed owner job.
        foreach (var row in await KeysAsync(db.Set<DbQueueSessionRow>().Where(x => x.LockOwnerJobId == job.Id &&
                     (x.PendingStateLeaseToken == job.LeaseToken || x.LockOwnerLeaseToken == job.LeaseToken)), ct))
        {
            var mine = ByKey(db, row).Where(x => x.LockOwnerJobId == job.Id);
            if (succeeded)
                await mine.Where(x => x.PendingStateLeaseToken == job.LeaseToken)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.StateJson, x => x.PendingStateJson), ct);
            await mine.Where(x => x.PendingStateLeaseToken == job.LeaseToken || x.LockOwnerLeaseToken == job.LeaseToken)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PendingStateJson, (string?)null).SetProperty(x => x.PendingStateLeaseToken, (Guid?)null)
                    .SetProperty(x => x.LockToken, x => x.LockOwnerLeaseToken == job.LeaseToken ? null : x.LockToken)
                    .SetProperty(x => x.LockedUntilUtc, x => x.LockOwnerLeaseToken == job.LeaseToken ? null : x.LockedUntilUtc)
                    .SetProperty(x => x.LockOwnerJobId, x => x.LockOwnerLeaseToken == job.LeaseToken ? null : x.LockOwnerJobId)
                    .SetProperty(x => x.LockOwnerLeaseToken, x => x.LockOwnerLeaseToken == job.LeaseToken ? null : x.LockOwnerLeaseToken)
                    .SetProperty(x => x.UpdatedUtc, now), ct);
        }
    }

    internal sealed record SessionKey(string QueueName, string SubscriptionId, string SessionId);

    /// <summary>
    /// Completion finds its own session rows with a plain read, then updates each by primary key. An UPDATE filtered on a
    /// non-key column may scan this small table on SQL Server and take update locks on other sessions' rows, which deadlocks
    /// with relays and receivers holding those rows in their own transactions (seen as error 1205 under load).
    /// </summary>
    internal static Task<List<SessionKey>> KeysAsync(IQueryable<DbQueueSessionRow> rows, CancellationToken ct) =>
        rows.AsNoTracking().OrderBy(x => x.QueueName).ThenBy(x => x.SubscriptionId).ThenBy(x => x.SessionId)
            .Select(x => new SessionKey(x.QueueName, x.SubscriptionId, x.SessionId)).ToListAsync(ct);

    internal static IQueryable<DbQueueSessionRow> ByKey(RunnerDb db, SessionKey key) =>
        db.Set<DbQueueSessionRow>().Where(x => x.QueueName == key.QueueName && x.SubscriptionId == key.SubscriptionId && x.SessionId == key.SessionId);

    /// <summary>Bounded: drops idle session rows (queue and topic) that hold no lock, state, job in flight or messages.</summary>
    internal static async Task<int> MaintainAsync(RunnerDb db, CancellationToken ct)
    {
        var idle = await db.Set<DbQueueSessionRow>().AsNoTracking()
            .Where(x => x.LockToken == null && x.StateJson == null && x.PendingStateLeaseToken == null && x.InFlightJobId == null &&
                !db.Set<DbQueueMessage>().Any(m => m.QueueName == x.QueueName && m.SessionId == x.SessionId))
            .OrderBy(x => x.QueueName).ThenBy(x => x.SubscriptionId).ThenBy(x => x.SessionId).Take(DbQueueLimits.MaxBatch).ToListAsync(ct);
        var removed = 0;
        foreach (var row in idle)
            removed += await db.Set<DbQueueSessionRow>().Where(x => x.QueueName == row.QueueName && x.SubscriptionId == row.SubscriptionId &&
                x.SessionId == row.SessionId && x.LockToken == null && x.StateJson == null && x.PendingStateLeaseToken == null && x.InFlightJobId == null)
                .ExecuteDeleteAsync(ct);
        return removed;
    }
}
