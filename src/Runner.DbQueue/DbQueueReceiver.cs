using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>A peek-locked message. <see cref="LockToken"/> is opaque: "{batch}.{sequence}".</summary>
public sealed record ReceivedMessage(string MessageId, string LockToken, long SequenceNumber, string Body, string? CorrelationId,
    string? SessionId, IReadOnlyDictionary<string, string> Properties, int DeliveryCount, DateTime EnqueuedUtc, DateTime LockedUntilUtc, int LockSeconds);

/// <summary>
/// Peek-lock receive for pull queues. Complete/DeadLetter are recorded against the consuming attempt and applied only
/// when it succeeds (in its completion transaction); a failed or lost attempt releases its locks for redelivery.
/// </summary>
public sealed class DbQueueReceiver(IDbContextFactory<RunnerDb> factory, DbQueueWork work, ClusterClock? clock = null)
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private DateTime UtcNow => clock?.UtcNow ?? DateTime.UtcNow;

    public async Task<IReadOnlyList<ReceivedMessage>> ReceiveAsync(HostCall call, string queue, int max, TimeSpan maxWait, string? sessionLock, CancellationToken ct)
    {
        if (max is < 1 or > DbQueueLimits.MaxBatch || maxWait < TimeSpan.Zero || maxWait > MaxWait) throw DbQueueLimits.Error("dbqueue_invalid_request");
        var deadline = DateTime.UtcNow + maxWait;
        var backoff = new IdleBackoff(200, 2);
        while (true)
        {
            var received = await TryReceiveAsync(call, queue, max, sessionLock, ct);
            if (received.Count > 0 || DateTime.UtcNow >= deadline) return received;
            var delay = backoff.Next();
            var remaining = deadline - DateTime.UtcNow;
            await Task.Delay(delay < remaining ? delay : remaining, ct);
        }
    }

    private async Task<IReadOnlyList<ReceivedMessage>> TryReceiveAsync(HostCall call, string queueName, int max, string? sessionLock, CancellationToken ct)
    {
        var job = call.Job;
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await LoadQueueAsync(db, queueName, ct);
        if (queue.Kind != DbQueueKinds.Queue) throw DbQueueLimits.Error("dbqueue_wrong_kind");
        if (queue.RequiresSession && sessionLock is null) throw DbQueueLimits.Error("dbqueue_session_required");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow;
        await JobStore.EnsureLeaseAsync(db, job, now, ct);
        var sessionId = queue.RequiresSession ? await DbQueueSessions.HoldSessionAsync(db, queue.Name, sessionLock!, job, now, ct) : null;
        var batch = Guid.NewGuid();
        var locked = new List<long>();
        for (var round = 0; round < 3 && locked.Count == 0; round++)
        {
            var candidates = FitResponse(await CandidatesAsync(db, queue.Name, sessionId, now, max, ct));
            if (candidates.Count == 0) break;
            var expired = candidates.Where(x => x.ExpiresUtc <= now).Select(x => x.SequenceNumber).ToList();
            var poison = candidates.Where(x => !(x.ExpiresUtc <= now) && x.DeliveryCount + 1 > queue.MaxDeliveryCount).Select(x => x.SequenceNumber).ToList();
            locked = candidates.Select(x => x.SequenceNumber).Except(expired).Except(poison).ToList();
            await DeadLetterAsync(db, expired, "expired", false, ct);
            await DeadLetterAsync(db, poison, "max_delivery_exceeded", true, ct);
            if (locked.Count > 0)
                await db.Set<DbQueueMessage>().Where(x => locked.Contains(x.SequenceNumber) && x.State == DbQueueStates.Ready)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.Locked).SetProperty(x => x.LockToken, batch)
                        .SetProperty(x => x.LockedUntilUtc, now.AddSeconds(queue.LockSeconds)).SetProperty(x => x.DeliveryCount, x => x.DeliveryCount + 1)
                        .SetProperty(x => x.LockOwnerJobId, job.Id).SetProperty(x => x.LockOwnerLeaseToken, job.LeaseToken)
                        .SetProperty(x => x.SettledByLeaseToken, (Guid?)null).SetProperty(x => x.SettleAction, (string?)null)
                        .SetProperty(x => x.SettleReason, (string?)null), ct);
        }
        var rows = locked.Count == 0 ? [] : await db.Set<DbQueueMessage>().AsNoTracking()
            .Where(x => x.LockToken == batch && x.LockOwnerLeaseToken == job.LeaseToken).OrderBy(x => x.SequenceNumber).ToListAsync(ct);
        if (rows.Count > 0) work.Mark(job.LeaseToken!.Value);
        await transaction.CommitAsync(ct);
        return rows.Select(x => ToReceived(x, queue.LockSeconds)).ToList();
    }

    /// <summary>Room for message bodies and properties in one host-call response, after envelope fields.</summary>
    internal const int ResponseBudgetBytes = HostOperationRegistry.MaxPayloadBytes - 64 * 1024;
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Keeps the leading candidates whose serialized bodies and properties fit one host-call response (always at least one),
    /// so a large batch is never locked and counted as a delivery when it could not be returned.
    /// </summary>
    private static List<DbQueueMessage> FitResponse(List<DbQueueMessage> candidates)
    {
        var total = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            total += Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(candidates[i].Body, Relaxed)) +
                (candidates[i].PropertiesJson is { } p ? 2 * Encoding.UTF8.GetByteCount(p) : 0) + 1024;
            if (i > 0 && total > ResponseBudgetBytes) return candidates[..i];
        }
        return candidates;
    }

    internal static ReceivedMessage ToReceived(DbQueueMessage x, int lockSeconds) => new(x.MessageId, $"{x.LockToken:N}.{x.SequenceNumber}", x.SequenceNumber, x.Body,
        x.CorrelationId, x.SessionId, x.PropertiesJson is null ? new Dictionary<string, string>() : JsonSerializer.Deserialize<Dictionary<string, string>>(x.PropertiesJson)!,
        x.DeliveryCount, x.EnqueuedUtc, x.LockedUntilUtc ?? x.EnqueuedUtc, lockSeconds);

    internal static async Task<DbQueueEntity> LoadQueueAsync(RunnerDb db, string name, CancellationToken ct)
    {
        if (!DbQueueLimits.Name().IsMatch(name ?? "")) throw DbQueueLimits.Error("dbqueue_unknown_queue");
        var queue = await db.Set<DbQueueEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct) ?? throw DbQueueLimits.Error("dbqueue_unknown_queue");
        return queue.Enabled ? queue : throw DbQueueLimits.Error("dbqueue_queue_disabled");
    }

    /// <summary>Ready, visible queue messages in FIFO order, row-locked and skipping rows other receivers hold.</summary>
    private static Task<List<DbQueueMessage>> CandidatesAsync(RunnerDb db, string queue, string? session, DateTime now, int max, CancellationToken ct)
    {
        var set = db.Set<DbQueueMessage>();
        IQueryable<DbQueueMessage> query;
        if (db.Database.IsNpgsql())
            query = session is null
                ? set.FromSql($"SELECT * FROM \"DbQueueMessages\" WHERE \"QueueName\" = {queue} AND \"SubscriptionId\" IS NULL AND \"State\" = 'Ready' AND \"VisibleUtc\" <= {now} ORDER BY \"SequenceNumber\" LIMIT {max} FOR UPDATE SKIP LOCKED")
                : set.FromSql($"SELECT * FROM \"DbQueueMessages\" WHERE \"QueueName\" = {queue} AND \"SubscriptionId\" IS NULL AND \"SessionId\" = {session} AND \"State\" = 'Ready' AND \"VisibleUtc\" <= {now} ORDER BY \"SequenceNumber\" LIMIT {max} FOR UPDATE SKIP LOCKED");
        else if (db.Database.IsSqlServer())
            query = session is null
                ? set.FromSql($"SELECT TOP ({max}) * FROM [dbo].[DbQueueMessages] WITH (UPDLOCK, READPAST, ROWLOCK) WHERE [QueueName] = {queue} AND [SubscriptionId] IS NULL AND [State] = N'Ready' AND [VisibleUtc] <= {now} ORDER BY [SequenceNumber]")
                : set.FromSql($"SELECT TOP ({max}) * FROM [dbo].[DbQueueMessages] WITH (UPDLOCK, READPAST, ROWLOCK) WHERE [QueueName] = {queue} AND [SubscriptionId] IS NULL AND [SessionId] = {session} AND [State] = N'Ready' AND [VisibleUtc] <= {now} ORDER BY [SequenceNumber]");
        else
        {
            // SQLite is single-node: writers serialize, and the state check on every update fences concurrent receivers.
            var local = set.Where(x => x.QueueName == queue && x.SubscriptionId == null && x.State == DbQueueStates.Ready && x.VisibleUtc <= now);
            if (session is not null) local = local.Where(x => x.SessionId == session);
            return local.OrderBy(x => x.SequenceNumber).Take(max).AsNoTracking().ToListAsync(ct);
        }
        return query.AsNoTracking().ToListAsync(ct);
    }

    private static Task DeadLetterAsync(RunnerDb db, List<long> ids, string reason, bool delivered, CancellationToken ct) => ids.Count == 0 ? Task.CompletedTask :
        db.Set<DbQueueMessage>().Where(x => ids.Contains(x.SequenceNumber) && x.State == DbQueueStates.Ready)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.DeadLetter).SetProperty(x => x.DeadLetterReason, reason)
                .SetProperty(x => x.DeliveryCount, x => delivered ? x.DeliveryCount + 1 : x.DeliveryCount), ct);

    public Task CompleteAsync(HostCall call, string queue, string lockToken, CancellationToken ct) => SettleAsync(call, queue, lockToken, "complete", null, ct);

    public Task DeadLetterAsync(HostCall call, string queue, string lockToken, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > DbQueueLimits.MaxReasonLength) throw DbQueueLimits.Error("dbqueue_invalid_request");
        return SettleAsync(call, queue, lockToken, "deadletter", reason, ct);
    }

    private async Task SettleAsync(HostCall call, string queue, string lockToken, string action, string? reason, CancellationToken ct)
    {
        var (batch, sequence) = ParseLock(lockToken);
        var job = call.Job;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow;
        await JobStore.EnsureLeaseAsync(db, job, now, ct);
        var settled = await Owned(db, queue, batch, sequence, job, now).ExecuteUpdateAsync(s => s.SetProperty(x => x.SettledByLeaseToken, job.LeaseToken)
            .SetProperty(x => x.SettleAction, action).SetProperty(x => x.SettleReason, reason), ct);
        if (settled != 1) throw DbQueueLimits.Error("dbqueue_lock_lost");
        await transaction.CommitAsync(ct);
    }

    /// <summary>Returns the message to the queue immediately (its delivery count stays incremented).</summary>
    public async Task AbandonAsync(HostCall call, string queue, string lockToken, CancellationToken ct)
    {
        var (batch, sequence) = ParseLock(lockToken);
        var job = call.Job;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow;
        await JobStore.EnsureLeaseAsync(db, job, now, ct);
        if (await Release(Owned(db, queue, batch, sequence, job, now), ct) != 1) throw DbQueueLimits.Error("dbqueue_lock_lost");
        await transaction.CommitAsync(ct);
    }

    public async Task<DateTime> RenewLockAsync(HostCall call, string queue, string lockToken, CancellationToken ct)
    {
        var (batch, sequence) = ParseLock(lockToken);
        var job = call.Job;
        await using var db = await factory.CreateDbContextAsync(ct);
        var entity = await LoadQueueAsync(db, queue, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = UtcNow; var until = now.AddSeconds(entity.LockSeconds);
        await JobStore.EnsureLeaseAsync(db, job, now, ct);
        if (await Owned(db, queue, batch, sequence, job, now).ExecuteUpdateAsync(s => s.SetProperty(x => x.LockedUntilUtc, until), ct) != 1)
            throw DbQueueLimits.Error("dbqueue_lock_lost");
        await transaction.CommitAsync(ct);
        return until;
    }

    private static IQueryable<DbQueueMessage> Owned(RunnerDb db, string queue, Guid batch, long sequence, Job job, DateTime now) =>
        db.Set<DbQueueMessage>().Where(x => x.QueueName == queue && x.SequenceNumber == sequence && x.LockToken == batch &&
            x.State == DbQueueStates.Locked && x.LockOwnerLeaseToken == job.LeaseToken && x.LockedUntilUtc > now);

    internal static Task<int> Release(IQueryable<DbQueueMessage> rows, CancellationToken ct) =>
        rows.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.Ready).SetProperty(x => x.LockToken, (Guid?)null)
            .SetProperty(x => x.LockedUntilUtc, (DateTime?)null).SetProperty(x => x.LockOwnerJobId, (Guid?)null)
            .SetProperty(x => x.LockOwnerLeaseToken, (Guid?)null).SetProperty(x => x.SettledByLeaseToken, (Guid?)null)
            .SetProperty(x => x.SettleAction, (string?)null).SetProperty(x => x.SettleReason, (string?)null), ct);

    private static (Guid Batch, long Sequence) ParseLock(string token)
    {
        var parts = (token ?? "").Split('.');
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out var batch) && long.TryParse(parts[1], out var sequence)
            ? (batch, sequence) : throw DbQueueLimits.Error("dbqueue_lock_lost");
    }

    /// <summary>
    /// Inside the attempt's completion transaction: on success apply its recorded settlements (complete deletes, dead-letter
    /// moves); then return every lock it still holds to the queue.
    /// </summary>
    internal static async Task CompleteLocksAsync(RunnerDb db, Job job, bool succeeded, CancellationToken ct)
    {
        var mine = db.Set<DbQueueMessage>().Where(x => x.LockOwnerJobId == job.Id && x.State == DbQueueStates.Locked && x.LockOwnerLeaseToken == job.LeaseToken);
        if (succeeded)
        {
            await mine.Where(x => x.SettledByLeaseToken == job.LeaseToken && x.SettleAction == "complete").ExecuteDeleteAsync(ct);
            await mine.Where(x => x.SettledByLeaseToken == job.LeaseToken && x.SettleAction == "deadletter")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.DeadLetter).SetProperty(x => x.DeadLetterReason, x => x.SettleReason)
                    .SetProperty(x => x.LockToken, (Guid?)null).SetProperty(x => x.LockedUntilUtc, (DateTime?)null)
                    .SetProperty(x => x.LockOwnerJobId, (Guid?)null).SetProperty(x => x.LockOwnerLeaseToken, (Guid?)null)
                    .SetProperty(x => x.SettledByLeaseToken, (Guid?)null).SetProperty(x => x.SettleAction, (string?)null), ct);
        }
        await Release(mine, ct);
    }

    /// <summary>Bounded: releases locks that expired or whose owning attempt no longer runs, and dead-letters expired messages.</summary>
    internal static async Task<int> MaintainAsync(RunnerDb db, DateTime now, CancellationToken ct)
    {
        // The release repeats the stale predicate: a row another node released and a consumer re-locked since the select is left alone.
        IQueryable<DbQueueMessage> Stale() => db.Set<DbQueueMessage>()
            .Where(m => m.State == DbQueueStates.Locked && (m.LockedUntilUtc <= now || !db.Jobs.Any(j => j.Id == m.LockOwnerJobId &&
                j.LeaseToken == m.LockOwnerLeaseToken && j.State == JobState.Running && j.LeaseUntilUtc > now)));
        var stale = await Stale().AsNoTracking().OrderBy(m => m.SequenceNumber).Select(m => m.SequenceNumber).Take(DbQueueLimits.MaxBatch).ToListAsync(ct);
        var done = stale.Count == 0 ? 0 : await Release(Stale().Where(m => stale.Contains(m.SequenceNumber)), ct);
        var expired = await db.Set<DbQueueMessage>().AsNoTracking().Where(m => m.State == DbQueueStates.Ready && m.ExpiresUtc <= now)
            .OrderBy(m => m.SequenceNumber).Select(m => m.SequenceNumber).Take(DbQueueLimits.MaxBatch).ToListAsync(ct);
        await DeadLetterAsync(db, expired, "expired", false, ct);
        return done + expired.Count;
    }
}
