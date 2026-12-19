using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
namespace Runner.DbQueue;

public sealed record SendRequest(string Queue, string Body, string? MessageId, string? CorrelationId, string? SessionId,
    IReadOnlyDictionary<string, string>? Properties, int? DelaySeconds, int? TtlSeconds);

public static partial class DbQueueLimits
{
    public const int MaxBodyBytes = 256 * 1024, MaxPropertiesBytes = 16 * 1024, MaxIdLength = 128, MaxBatch = 100, MaxReasonLength = 256;
    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_.-]{0,119}$")] public static partial Regex Name();
    public static JobExecutionException Error(string code) => new(code);
}

/// <summary>Lease-fenced sends staged by an attempt (transactional outbox) and bounded maintenance.</summary>
public sealed class DbQueueStore(IDbContextFactory<RunnerDb> factory, DbQueueWork work, ClusterClock? clock = null)
{
    private DateTime UtcNow => clock?.UtcNow ?? DateTime.UtcNow;
    /// <summary>Wakes the relay and waiting receivers after a change made outside a job (for example a requeue).</summary>
    public void Pulse() => work.Pulse();

    /// <summary>Stages a message for the calling attempt; it is published only if that attempt succeeds. Returns the MessageId.</summary>
    public async Task<string> SendAsync(HostCall call, SendRequest request, CancellationToken ct)
    {
        Validate(request);
        var job = call.Job;
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await CheckQueueAsync(db, request, ct);
        var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await JobStore.EnsureLeaseAsync(db, job, UtcNow, ct);
        work.Mark(job.LeaseToken!.Value);
        // A repeated send of the same MessageId within one attempt is a no-op (for example a replayed step).
        if (await db.Set<DbQueueMessage>().AnyAsync(x => x.SourceJobId == job.Id && x.SourceLeaseToken == job.LeaseToken && x.QueueName == queue.Name &&
                x.MessageId == messageId && x.State == DbQueueStates.Staged, ct)) return messageId;
        var row = NewRow(queue, request, messageId);
        row.SourceJobId = job.Id; row.SourceLeaseToken = job.LeaseToken;
        db.Add(row);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return messageId;
    }

    private static async Task<DbQueueEntity> CheckQueueAsync(RunnerDb db, SendRequest request, CancellationToken ct)
    {
        var queue = await db.Set<DbQueueEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == request.Queue, ct)
            ?? throw DbQueueLimits.Error("dbqueue_unknown_queue");
        if (!queue.Enabled) throw DbQueueLimits.Error("dbqueue_queue_disabled");
        if (queue.RequiresSession && string.IsNullOrEmpty(request.SessionId)) throw DbQueueLimits.Error("dbqueue_session_required");
        if (!queue.RequiresSession && request.SessionId is not null) throw DbQueueLimits.Error("dbqueue_session_not_enabled");
        return queue;
    }

    private DbQueueMessage NewRow(DbQueueEntity queue, SendRequest request, string messageId) => new()
    {
        QueueName = queue.Name, MessageId = messageId, CorrelationId = request.CorrelationId, SessionId = request.SessionId,
        Body = request.Body, PropertiesJson = request.Properties is { Count: > 0 } p ? JsonSerializer.Serialize(p) : null,
        State = DbQueueStates.Staged, EnqueuedUtc = UtcNow, VisibleUtc = UtcNow, DelaySeconds = request.DelaySeconds, TtlSeconds = request.TtlSeconds
    };

    private static void Validate(SendRequest request)
    {
        if (!DbQueueLimits.Name().IsMatch(request.Queue ?? "")) throw DbQueueLimits.Error("dbqueue_unknown_queue");
        if (request.Body is null) throw DbQueueLimits.Error("dbqueue_invalid_request");
        if (Encoding.UTF8.GetByteCount(request.Body) > DbQueueLimits.MaxBodyBytes) throw DbQueueLimits.Error("dbqueue_body_too_large");
        foreach (var id in new[] { request.MessageId, request.CorrelationId, request.SessionId })
            if (id is not null && (id.Length is 0 or > DbQueueLimits.MaxIdLength)) throw DbQueueLimits.Error("dbqueue_invalid_request");
        if (request.DelaySeconds is < 0 or > 31 * 86400 || request.TtlSeconds is <= 0 or > 366 * 86400) throw DbQueueLimits.Error("dbqueue_invalid_request");
        if (request.Properties is { Count: > 0 } p && Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(p)) > DbQueueLimits.MaxPropertiesBytes)
            throw DbQueueLimits.Error("dbqueue_properties_too_large");
    }

    /// <summary>
    /// Publishes this attempt's staged sends (on success) or discards them (otherwise). Runs inside the job's completion
    /// transaction, so a message becomes visible exactly when the sending attempt commits success.
    /// </summary>
    internal static async Task CompleteSendsAsync(RunnerDb db, Job job, bool succeeded, DateTime now, CancellationToken ct)
    {
        var staged = db.Set<DbQueueMessage>().Where(x => x.SourceJobId == job.Id && x.SourceLeaseToken == job.LeaseToken && x.State == DbQueueStates.Staged);
        if (!succeeded) { await staged.ExecuteDeleteAsync(ct); return; }
        var rows = await staged.OrderBy(x => x.SequenceNumber).ToListAsync(ct);
        if (rows.Count == 0) return;
        var names = rows.Select(x => x.QueueName).Distinct().ToArray();
        var queues = await db.Set<DbQueueEntity>().AsNoTracking().Where(x => names.Contains(x.Name)).ToDictionaryAsync(x => x.Name, ct);
        foreach (var row in rows)
        {
            if (!queues.TryGetValue(row.QueueName, out var queue)) { db.Remove(row); continue; } // Queue deleted meanwhile.
            if (!await PublishAsync(db, queue, row, now, ct)) db.Remove(row);
        }
    }

    /// <summary>Makes a row Ready, honouring the duplicate window. Returns false when the MessageId is a recent duplicate.</summary>
    private static async Task<bool> PublishAsync(RunnerDb db, DbQueueEntity queue, DbQueueMessage row, DateTime now, CancellationToken ct)
    {
        if (queue.DuplicateWindowSeconds > 0)
        {
            // Claim the MessageId without a conflict error: a concurrent publisher's record makes this one a duplicate
            // instead of failing (and rolling back) the whole completion transaction.
            var until = DateTime.SpecifyKind(now.AddSeconds(queue.DuplicateWindowSeconds), DateTimeKind.Utc);
            if (await InsertDuplicateAsync(db, row.QueueName, row.MessageId, until, ct) == 0 &&
                await db.Set<DbQueueDuplicate>().Where(x => x.QueueName == row.QueueName && x.MessageId == row.MessageId && x.ExpiresUtc <= now)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresUtc, until), ct) == 0)
                return false;
        }
        row.State = DbQueueStates.Ready;
        row.EnqueuedUtc = now;
        row.VisibleUtc = now.AddSeconds(row.DelaySeconds ?? 0);
        var ttl = row.TtlSeconds ?? queue.DefaultTtlSeconds;
        row.ExpiresUtc = ttl is { } seconds ? now.AddSeconds(seconds) : null;
        row.SourceLeaseToken = null;
        return true;
    }

    private static Task<int> InsertDuplicateAsync(RunnerDb db, string queue, string messageId, DateTime until, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            return db.Database.ExecuteSqlAsync($"INSERT INTO \"DbQueueDuplicates\" (\"QueueName\", \"MessageId\", \"ExpiresUtc\") VALUES ({queue}, {messageId}, {until}) ON CONFLICT DO NOTHING", ct);
        if (db.Database.IsSqlServer())
            return db.Database.ExecuteSqlAsync($"INSERT INTO [dbo].[DbQueueDuplicates] ([QueueName], [MessageId], [ExpiresUtc]) SELECT {queue}, {messageId}, {until} WHERE NOT EXISTS (SELECT 1 FROM [dbo].[DbQueueDuplicates] WITH (UPDLOCK, HOLDLOCK) WHERE [QueueName] = {queue} AND [MessageId] = {messageId})", ct);
        return db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO \"DbQueueDuplicates\" (\"QueueName\", \"MessageId\", \"ExpiresUtc\") VALUES ({queue}, {messageId}, {until})", ct);
    }

    /// <summary>
    /// Publishes immediately, outside any job (the dashboard's Operator test send). There is no outbox here: the message
    /// is visible once this call returns. Returns the MessageId and whether it was published (false: duplicate).
    /// </summary>
    public async Task<(string MessageId, bool Published)> SendDirectAsync(SendRequest request, CancellationToken ct)
    {
        Validate(request);
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await CheckQueueAsync(db, request, ct);
        var row = NewRow(queue, request, request.MessageId ?? Guid.NewGuid().ToString("N"));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await PublishAsync(db, queue, row, UtcNow, ct)) return (row.MessageId, false);
        db.Add(row);
        try { await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct); }
        catch (DbUpdateException) { return (row.MessageId, false); } // A concurrent send of the same MessageId won the duplicate record.
        work.Pulse();
        return (row.MessageId, true);
    }

    /// <summary>
    /// How long past its lease an attempt still counts as running here. A completing worker checks its lease with its own
    /// sampled clock, which may lag this node's; without the grace its staged sends could be deleted just before it commits.
    /// </summary>
    public static readonly TimeSpan LeaseGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Bounded cleanup: staged sends of attempts that no longer hold a running lease (after <see cref="LeaseGrace"/>),
    /// expired duplicate records, and in-memory marks of attempts that ended without completing in this process.
    /// </summary>
    public async Task<int> MaintainAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var alive = now - LeaseGrace;
        var tracked = work.Snapshot(500);
        if (tracked.Count > 0)
        {
            var running = await db.Jobs.AsNoTracking().Where(j => j.LeaseToken != null && tracked.Contains(j.LeaseToken.Value) &&
                j.State == JobState.Running && j.LeaseUntilUtc > alive).Select(j => j.LeaseToken!.Value).ToListAsync(ct);
            foreach (var token in tracked.Except(running)) work.Clear(token);
        }
        var orphaned = await db.Set<DbQueueMessage>().AsNoTracking()
            .Where(m => m.State == DbQueueStates.Staged && !db.Jobs.Any(j => j.Id == m.SourceJobId && j.LeaseToken == m.SourceLeaseToken &&
                j.State == JobState.Running && j.LeaseUntilUtc > alive))
            .OrderBy(m => m.SequenceNumber).Select(m => m.SequenceNumber).Take(DbQueueLimits.MaxBatch).ToListAsync(ct);
        var removed = orphaned.Count == 0 ? 0 : await db.Set<DbQueueMessage>()
            .Where(m => orphaned.Contains(m.SequenceNumber) && m.State == DbQueueStates.Staged).ExecuteDeleteAsync(ct);
        var expiries = await db.Set<DbQueueDuplicate>().AsNoTracking().Where(x => x.ExpiresUtc <= now).OrderBy(x => x.ExpiresUtc)
            .Select(x => x.ExpiresUtc).Take(DbQueueLimits.MaxBatch).ToListAsync(ct);
        if (expiries.Count > 0) { var cutoff = expiries[^1]; removed += await db.Set<DbQueueDuplicate>().Where(x => x.ExpiresUtc <= cutoff).ExecuteDeleteAsync(ct); }
        return removed + await DbQueueReceiver.MaintainAsync(db, now, ct) + await DbQueueSessions.MaintainAsync(db, ct) + await DbQueueRelay.MaintainAsync(db, ct);
    }
}
