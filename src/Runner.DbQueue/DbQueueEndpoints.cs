using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.DbQueue;

public sealed record QueueInput(string? Name, string? Kind, bool RequiresSession, bool Enabled = true, int LockSeconds = 60, int MaxDeliveryCount = 10,
    int? DefaultTtlSeconds = null, int DuplicateWindowSeconds = 600);
/// <summary>
/// The settings an Admin may change after creation (name, kind and sessions are fixed). Omitted fields keep their value;
/// <see cref="DefaultTtlSeconds"/> 0 removes the default TTL.
/// </summary>
public sealed record QueueSettings(bool? Enabled = null, int? LockSeconds = null, int? MaxDeliveryCount = null, int? DefaultTtlSeconds = null, int? DuplicateWindowSeconds = null);
public sealed record SubscriptionInput(string? Name, string? TargetKind, string? JobType, string? PackageId, string? FlowName, int? FlowVersion, int? MaxAttempts, bool Enabled = true);
public sealed record TestSendInput(string? Body, string? MessageId, string? CorrelationId, string? SessionId, Dictionary<string, string>? Properties, int? DelaySeconds);

public sealed record QueueCounts(int Ready, int Locked, int Scheduled, int DeadLetter, int Staged);
/// <summary>A bulk dead-letter call's outcome: rows handled now and dead letters still left.</summary>
public sealed record BulkResult(int Processed, int Remaining);
public sealed record QueueView(string Name, string Kind, bool RequiresSession, bool Enabled, int LockSeconds, int MaxDeliveryCount, int? DefaultTtlSeconds,
    int DuplicateWindowSeconds, QueueCounts Counts, int Subscriptions);
public sealed record SubscriptionView(Guid Id, string Name, string TargetKind, string? JobType, string? PackageId, string? FlowName, int? FlowVersion, bool Enabled, int MaxAttempts);
/// <summary>A dead-lettered message (<c>message</c>) or a topic delivery job that ran out of attempts (<c>job</c>). Preview: first 512 characters, Operator+ only.</summary>
public sealed record DeadLetterView(Guid Id, string Kind, string? Subscription, string? MessageId, string? Reason, int DeliveryCount, DateTime? EnqueuedUtc, string? Preview);

/// <summary>HTTP-free outcome of an admin action: status, response body and secret-free audit details (never a message body).</summary>
public sealed record AdminOutcome(int Status, object? Body = null, object? Audit = null)
{
    public static AdminOutcome Error(int status, string error) => new(status, new { error });
}

/// <summary>Queue administration behind <c>/api/queues</c> (Admin writes, Viewer reads) and <c>/api/queue-ops</c> (Operator).</summary>
public sealed partial class DbQueueAdmin(IDbContextFactory<RunnerDb> factory, DbQueueStore store, ClusterClock? clock = null, IOptions<RunnerOptions>? runner = null)
{
    public const int PageSize = 50, PreviewLength = 512;
    private DateTime UtcNow => clock?.UtcNow ?? DateTime.UtcNow;
    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_.-]{0,199}$")] private static partial Regex JobType();

    private static string? Check(QueueSettings s, bool create) =>
        s.LockSeconds is < 5 or > 3600 ? "lockSeconds must be 5–3600"
        : s.MaxDeliveryCount is < 1 or > 1000 ? "maxDeliveryCount must be 1–1000"
        : s.DefaultTtlSeconds is < 0 or > 366 * 86400 || (create && s.DefaultTtlSeconds == 0) ? "defaultTtlSeconds must be empty or 1–31622400"
        : s.DuplicateWindowSeconds is < 0 or > 7 * 86400 ? "duplicateWindowSeconds must be 0–604800" : null;

    public async Task<AdminOutcome> CreateQueueAsync(QueueInput input, CancellationToken ct = default)
    {
        if (input.Name is null || !DbQueueLimits.Name().IsMatch(input.Name)) return AdminOutcome.Error(400, "Name must start with a letter and use letters, digits, '.', '_' or '-' (max 120)");
        if (input.Kind is not (DbQueueKinds.Queue or DbQueueKinds.Topic)) return AdminOutcome.Error(400, "kind must be queue or topic");
        var settings = new QueueSettings(input.Enabled, input.LockSeconds, input.MaxDeliveryCount, input.DefaultTtlSeconds, input.DuplicateWindowSeconds);
        if (Check(settings, create: true) is { } error) return AdminOutcome.Error(400, error);
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Add(new DbQueueEntity { Name = input.Name, Kind = input.Kind, RequiresSession = input.RequiresSession, Enabled = input.Enabled, LockSeconds = input.LockSeconds,
            MaxDeliveryCount = input.MaxDeliveryCount, DefaultTtlSeconds = input.DefaultTtlSeconds, DuplicateWindowSeconds = input.DuplicateWindowSeconds, CreatedUtc = UtcNow });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return AdminOutcome.Error(409, "A queue or topic with this name exists"); }
        return new(201, new { name = input.Name, kind = input.Kind }, new { queue = input.Name, input.Kind, input.RequiresSession });
    }

    public async Task<AdminOutcome> UpdateQueueAsync(string name, QueueSettings settings, CancellationToken ct = default)
    {
        if (Check(settings, create: false) is { } error) return AdminOutcome.Error(400, error);
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await db.Set<DbQueueEntity>().SingleOrDefaultAsync(x => x.Name == name, ct);
        if (queue is null) return AdminOutcome.Error(404, "Unknown queue");
        queue.Enabled = settings.Enabled ?? queue.Enabled;
        queue.LockSeconds = settings.LockSeconds ?? queue.LockSeconds;
        queue.MaxDeliveryCount = settings.MaxDeliveryCount ?? queue.MaxDeliveryCount;
        if (settings.DefaultTtlSeconds is { } ttl) queue.DefaultTtlSeconds = ttl == 0 ? null : ttl;
        queue.DuplicateWindowSeconds = settings.DuplicateWindowSeconds ?? queue.DuplicateWindowSeconds;
        await db.SaveChangesAsync(ct);
        return new(204, null, new { queue = name, settings });
    }

    /// <summary>
    /// Deletes a queue or topic with its messages (dead letters included), subscriptions, session rows and duplicate records,
    /// in one transaction. Delivery jobs already created stay in job history.
    /// </summary>
    public async Task<AdminOutcome> DeleteQueueAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The queue row first: a concurrent send or receive that loads it afterwards fails with dbqueue_unknown_queue.
        if (await db.Set<DbQueueEntity>().Where(x => x.Name == name).ExecuteDeleteAsync(ct) == 0) return AdminOutcome.Error(404, "Unknown queue");
        var messages = await db.Set<DbQueueMessage>().Where(x => x.QueueName == name).ExecuteDeleteAsync(ct);
        var subscriptions = await db.Set<DbQueueSubscription>().Where(x => x.QueueName == name).ExecuteDeleteAsync(ct);
        await db.Set<DbQueueSessionRow>().Where(x => x.QueueName == name).ExecuteDeleteAsync(ct);
        await db.Set<DbQueueDuplicate>().Where(x => x.QueueName == name).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return new(204, null, new { queue = name, action = "delete", messages, subscriptions });
    }

    public async Task<IReadOnlyList<QueueView>> ListAsync(int page, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var queues = await db.Set<DbQueueEntity>().AsNoTracking().OrderBy(x => x.Name).Skip(Math.Clamp(page, 0, 10000) * PageSize).Take(PageSize).ToListAsync(ct);
        return await ViewsAsync(db, queues, ct);
    }

    public async Task<QueueView?> StatsAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await db.Set<DbQueueEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct);
        return queue is null ? null : (await ViewsAsync(db, [queue], ct))[0];
    }

    /// <summary>One grouped count query and one subscription count query per page.</summary>
    private async Task<IReadOnlyList<QueueView>> ViewsAsync(RunnerDb db, List<DbQueueEntity> queues, CancellationToken ct)
    {
        var names = queues.Select(x => x.Name).ToArray();
        var now = UtcNow;
        var counts = await db.Set<DbQueueMessage>().AsNoTracking().Where(x => names.Contains(x.QueueName))
            .GroupBy(x => new { x.QueueName, x.State, Scheduled = x.VisibleUtc > now })
            .Select(g => new { g.Key.QueueName, g.Key.State, g.Key.Scheduled, Count = g.Count() }).ToListAsync(ct);
        var subscriptions = await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => names.Contains(x.QueueName))
            .GroupBy(x => x.QueueName).Select(g => new { Name = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Name, x => x.Count, ct);
        int Count(string queue, string state, bool? scheduled = null) =>
            counts.Where(c => c.QueueName == queue && c.State == state && (scheduled is null || c.Scheduled == scheduled)).Sum(c => c.Count);
        return queues.Select(q => new QueueView(q.Name, q.Kind, q.RequiresSession, q.Enabled, q.LockSeconds, q.MaxDeliveryCount, q.DefaultTtlSeconds, q.DuplicateWindowSeconds,
            new QueueCounts(Count(q.Name, DbQueueStates.Ready, false), Count(q.Name, DbQueueStates.Locked), Count(q.Name, DbQueueStates.Ready, true),
                Count(q.Name, DbQueueStates.DeadLetter), Count(q.Name, DbQueueStates.Staged)),
            subscriptions.GetValueOrDefault(q.Name))).ToList();
    }

    public async Task<IReadOnlyList<SubscriptionView>?> SubscriptionsAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!await db.Set<DbQueueEntity>().AnyAsync(x => x.Name == name, ct)) return null;
        return await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => x.QueueName == name).OrderBy(x => x.Name)
            .Select(x => new SubscriptionView(x.Id, x.Name, x.TargetKind, x.JobType, x.PackageId, x.FlowName, x.FlowVersion, x.Enabled, x.MaxAttempts)).ToListAsync(ct);
    }

    public async Task<AdminOutcome> CreateSubscriptionAsync(string name, SubscriptionInput input, CancellationToken ct = default)
    {
        if (input.Name is null || !DbQueueLimits.Name().IsMatch(input.Name)) return AdminOutcome.Error(400, "Subscription name must start with a letter and use letters, digits, '.', '_' or '-'");
        if (input.MaxAttempts is < 1 or > 100) return AdminOutcome.Error(400, "maxAttempts must be 1–100");
        var target = input.TargetKind switch
        {
            "job" when (input.JobType is null) == (input.PackageId is null) => "A job target needs exactly one of jobType or packageId",
            "job" when !JobType().IsMatch(input.JobType ?? input.PackageId!) => "jobType/packageId must use letters, digits, '.', '_' or '-'",
            "job" => null,
            "flow" when input.FlowName is null || !DbQueueLimits.Name().IsMatch(input.FlowName) || input.FlowVersion is not >= 1 => "A flow target needs flowName and a pinned flowVersion",
            "flow" => null,
            _ => "targetKind must be job or flow"
        };
        if (target is not null) return AdminOutcome.Error(400, target);
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await db.Set<DbQueueEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct);
        if (queue is null) return AdminOutcome.Error(404, "Unknown queue");
        if (queue.Kind != DbQueueKinds.Topic) return AdminOutcome.Error(400, "Only topics have subscriptions");
        var subscription = new DbQueueSubscription { QueueName = name, Name = input.Name, TargetKind = input.TargetKind!, JobType = input.TargetKind == "job" ? input.JobType : null,
            PackageId = input.TargetKind == "job" ? input.PackageId : null, FlowName = input.TargetKind == "flow" ? input.FlowName : null,
            FlowVersion = input.TargetKind == "flow" ? input.FlowVersion : null, Enabled = input.Enabled, MaxAttempts = input.MaxAttempts ?? 5, CreatedUtc = UtcNow };
        db.Add(subscription);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return AdminOutcome.Error(409, "A subscription with this name exists"); }
        return new(201, new { subscription.Id, subscription.Name }, new { topic = name, subscription = input.Name, input.TargetKind, input.JobType, input.PackageId, input.FlowName, input.FlowVersion });
    }

    /// <summary>Deletes a subscription with its undelivered copies and session rows; jobs already started keep running.</summary>
    public async Task<AdminOutcome> DeleteSubscriptionAsync(string name, string subscriptionName, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var subscription = await db.Set<DbQueueSubscription>().SingleOrDefaultAsync(x => x.QueueName == name && x.Name == subscriptionName, ct);
        if (subscription is null) return AdminOutcome.Error(404, "Unknown subscription");
        var key = subscription.Id.ToString("N");
        var copies = await db.Set<DbQueueMessage>().Where(x => x.SubscriptionId == subscription.Id).ExecuteDeleteAsync(ct);
        await db.Set<DbQueueSessionRow>().Where(x => x.QueueName == name && x.SubscriptionId == key).ExecuteDeleteAsync(ct);
        db.Remove(subscription);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return new(204, null, new { topic = name, subscription = subscriptionName, removedCopies = copies });
    }

    /// <summary>Dead-lettered messages, and for a topic the delivery jobs that exhausted their attempts (up to one page of each).</summary>
    public async Task<IReadOnlyList<DeadLetterView>?> DeadLettersAsync(string name, int page, bool preview, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var queue = await db.Set<DbQueueEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct);
        if (queue is null) return null;
        var skip = Math.Clamp(page, 0, 10000) * PageSize;
        var subscriptions = await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => x.QueueName == name).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var messages = await db.Set<DbQueueMessage>().AsNoTracking().Where(x => x.QueueName == name && x.State == DbQueueStates.DeadLetter)
            .OrderBy(x => x.SequenceNumber).Skip(skip).Take(PageSize)
            .Select(x => new { x.Id, x.SubscriptionId, x.MessageId, x.DeadLetterReason, x.DeliveryCount, x.EnqueuedUtc,
                Preview = preview ? x.Body.Substring(0, Math.Min(x.Body.Length, PreviewLength)) : null }).ToListAsync(ct);
        var result = messages.Select(m => new DeadLetterView(m.Id, "message", m.SubscriptionId is { } s ? subscriptions.GetValueOrDefault(s) : null, m.MessageId,
            m.DeadLetterReason, m.DeliveryCount, m.EnqueuedUtc, m.Preview)).ToList();
        if (queue.Kind == DbQueueKinds.Topic && subscriptions.Count > 0)
        {
            var keys = subscriptions.Keys.Select(x => x.ToString("N")).ToArray();
            var jobs = await DeliveryJobs(db, keys).Where(x => x.State == JobState.DeadLetter).OrderBy(x => x.FinishedUtc).Skip(skip).Take(PageSize)
                .Select(x => new { x.Id, x.IdempotencyKey, x.ErrorCode, x.Attempts, x.CreatedUtc }).ToListAsync(ct);
            result.AddRange(jobs.Select(j => new DeadLetterView(j.Id, "job", subscriptions.GetValueOrDefault(Guid.ParseExact(j.IdempotencyKey!.Substring(8, 32), "N")),
                null, j.ErrorCode, j.Attempts, j.CreatedUtc, null)));
        }
        return result;
    }

    /// <summary>Delivery jobs carry <c>dbqueue:{subscription:N}:{copy:N}</c> as their idempotency key.</summary>
    private static IQueryable<Job> DeliveryJobs(RunnerDb db, string[] subscriptionKeys) =>
        db.Jobs.Where(x => x.IdempotencyKey != null && x.IdempotencyKey.StartsWith("dbqueue:") && subscriptionKeys.Contains(x.IdempotencyKey.Substring(8, 32)));

    /// <summary>Returns a dead-lettered message to the queue with a fresh delivery count, or retries a dead-lettered topic delivery job.</summary>
    public async Task<AdminOutcome> RequeueAsync(string name, Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = UtcNow;
        var n = await RequeueMessagesAsync(db.Set<DbQueueMessage>().Where(x => x.Id == id && x.QueueName == name && x.State == DbQueueStates.DeadLetter), now, ct);
        if (n == 1) { store.Pulse(); return new(204, null, new { queue = name, message = id, action = "requeue" }); }
        var keys = await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => x.QueueName == name).Select(x => x.Id).ToListAsync(ct);
        if (keys.Count == 0) return AdminOutcome.Error(404, "No dead-lettered message or delivery job with this ID");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        if (!await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) return QueueFull;
        var job = await DeliveryJobs(db, keys.Select(x => x.ToString("N")).ToArray()).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.State == JobState.DeadLetter, ct);
        if (job is null) return AdminOutcome.Error(404, "No dead-lettered message or delivery job with this ID");
        // A session topic keeps one delivery in flight per session: the retried job must take the session back first.
        if (await db.Set<DbQueueEntity>().AnyAsync(x => x.Name == name && x.RequiresSession, ct) && DbQueueRelay.DeliverySessionId(job) is { } session &&
            !await DbQueueRelay.TakeSessionAsync(factory, db, name, Guid.ParseExact(job.IdempotencyKey!.Substring(8, 32), "N"), session, job.Id, now, ct))
            return SessionBusy;
        n = await db.Jobs.Where(x => x.Id == id && x.State == JobState.DeadLetter)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, JobState.Pending).SetProperty(x => x.Attempts, 0).SetProperty(x => x.AvailableUtc, now)
                .SetProperty(x => x.FinishedUtc, (DateTime?)null).SetProperty(x => x.CancellationRequested, false)
                .SetProperty(x => x.ResultJson, (string?)null).SetProperty(x => x.ErrorCode, (string?)null), ct);
        await transaction.CommitAsync(ct);
        return n == 1 ? new(204, null, new { topic = name, job = id, action = "retry" }) : AdminOutcome.Error(404, "No dead-lettered message or delivery job with this ID");
    }

    public async Task<AdminOutcome> DeleteDeadLetterAsync(string name, Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.Set<DbQueueMessage>().Where(x => x.Id == id && x.QueueName == name && x.State == DbQueueStates.DeadLetter).ExecuteDeleteAsync(ct) == 1)
            return new(204, null, new { queue = name, message = id, action = "delete" });
        // Dead-lettered delivery jobs stay in job history and leave through retention.
        return await db.Jobs.AnyAsync(x => x.Id == id && x.IdempotencyKey != null && x.IdempotencyKey.StartsWith("dbqueue:"), ct)
            ? AdminOutcome.Error(409, "Delivery jobs leave through job retention; retry or keep them")
            : AdminOutcome.Error(404, "No dead-lettered message with this ID");
    }

    public const int BulkBatch = 1000;
    private static readonly AdminOutcome QueueFull = AdminOutcome.Error(409, "The job queue is full");
    private static readonly AdminOutcome SessionBusy = AdminOutcome.Error(409, "The session has another delivery in flight; retry after it finishes");

    /// <summary>The subscription and session of a delivery job, read by primary key without a transaction.</summary>
    private static async Task<(string Subscription, string Session)?> DeliverySessionAsync(RunnerDb db, Guid id, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().Where(x => x.Id == id).Select(x => new Job { Type = x.Type, Payload = x.Payload, IdempotencyKey = x.IdempotencyKey })
            .SingleOrDefaultAsync(ct);
        return job?.IdempotencyKey is { Length: >= 40 } key && DbQueueRelay.DeliverySessionId(job) is { } session ? (key.Substring(8, 32), session) : null;
    }
    private static Task<int> RequeueMessagesAsync(IQueryable<DbQueueMessage> messages, DateTime now, CancellationToken ct) =>
        messages.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.Ready).SetProperty(x => x.DeliveryCount, 0)
            .SetProperty(x => x.DeadLetterReason, (string?)null).SetProperty(x => x.VisibleUtc, now)
            .SetProperty(x => x.ExpiresUtc, x => x.ExpiresUtc <= now ? null : x.ExpiresUtc)
            .SetProperty(x => x.LockToken, (Guid?)null).SetProperty(x => x.LockedUntilUtc, (DateTime?)null)
            .SetProperty(x => x.LockOwnerJobId, (Guid?)null).SetProperty(x => x.LockOwnerLeaseToken, (Guid?)null)
            .SetProperty(x => x.SettledByLeaseToken, (Guid?)null).SetProperty(x => x.SettleAction, (string?)null).SetProperty(x => x.SettleReason, (string?)null), ct);

    private static IQueryable<DbQueueMessage> DeadMessages(RunnerDb db, string name) =>
        db.Set<DbQueueMessage>().Where(x => x.QueueName == name && x.State == DbQueueStates.DeadLetter);

    private static async Task<int> DeadLetterJobCountAsync(RunnerDb db, string name, CancellationToken ct)
    {
        var keys = await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => x.QueueName == name).Select(x => x.Id).ToListAsync(ct);
        return keys.Count == 0 ? 0 : await DeliveryJobs(db, keys.Select(x => x.ToString("N")).ToArray()).CountAsync(x => x.State == JobState.DeadLetter, ct);
    }

    /// <summary>
    /// Requeues at most <see cref="BulkBatch"/> dead letters per call, oldest first: messages in one set-based update, then
    /// dead-lettered topic delivery jobs one by one (each takes admission and session locks) until the batch or job capacity is used.
    /// </summary>
    public async Task<AdminOutcome> RequeueAllAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!await db.Set<DbQueueEntity>().AnyAsync(x => x.Name == name, ct)) return AdminOutcome.Error(404, "Unknown queue or topic");
        var now = UtcNow;
        var ids = await DeadMessages(db, name).OrderBy(x => x.SequenceNumber).Select(x => x.Id).Take(BulkBatch).ToListAsync(ct);
        var processed = ids.Count == 0 ? 0 : await RequeueMessagesAsync(DeadMessages(db, name).Where(x => ids.Contains(x.Id)), now, ct);
        if (processed > 0) store.Pulse();
        if (processed < BulkBatch)
        {
            var keys = await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => x.QueueName == name).Select(x => x.Id).ToListAsync(ct);
            if (keys.Count > 0)
            {
                var jobs = await DeliveryJobs(db, keys.Select(x => x.ToString("N")).ToArray()).AsNoTracking().Where(x => x.State == JobState.DeadLetter).OrderBy(x => x.FinishedUtc)
                    .Select(x => x.Id).Take(BulkBatch - processed).ToListAsync(ct);
                // A busy session is tried once per call: its later jobs are skipped without a transaction. Other sessions still get
                // their retries; skipped jobs stay in `remaining` for a later call.
                var busy = new HashSet<(string Subscription, string Session)>();
                foreach (var job in jobs)
                {
                    if (busy.Count > 0 && await DeliverySessionAsync(db, job, ct) is { } held && busy.Contains(held)) continue;
                    var outcome = await RequeueAsync(name, job, ct);
                    if (outcome.Status == 204) processed++;
                    else if (ReferenceEquals(outcome, QueueFull)) break; // the rest stays for a later call
                    else if (ReferenceEquals(outcome, SessionBusy) && await DeliverySessionAsync(db, job, ct) is { } taken) busy.Add(taken);
                }
            }
        }
        var remaining = await DeadMessages(db, name).CountAsync(ct) + await DeadLetterJobCountAsync(db, name, ct);
        return new(200, new BulkResult(processed, remaining), new { queue = name, action = "requeue-all", processed });
    }

    /// <summary>Deletes at most <see cref="BulkBatch"/> dead-lettered messages per call; delivery jobs leave through job retention.</summary>
    public async Task<AdminOutcome> PurgeDeadLettersAsync(string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!await db.Set<DbQueueEntity>().AnyAsync(x => x.Name == name, ct)) return AdminOutcome.Error(404, "Unknown queue or topic");
        var ids = await DeadMessages(db, name).OrderBy(x => x.SequenceNumber).Select(x => x.Id).Take(BulkBatch).ToListAsync(ct);
        var processed = ids.Count == 0 ? 0 : await DeadMessages(db, name).Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct);
        var remaining = await DeadMessages(db, name).CountAsync(ct);
        return new(200, new BulkResult(processed, remaining), new { queue = name, action = "purge-deadletters", processed });
    }

    /// <summary>Operator test send: published immediately (no job, so no outbox), subject to the queue's duplicate window.</summary>
    public async Task<AdminOutcome> TestSendAsync(string name, TestSendInput input, CancellationToken ct = default)
    {
        try
        {
            var (messageId, published) = await store.SendDirectAsync(new SendRequest(name, input.Body!, input.MessageId, input.CorrelationId, input.SessionId,
                input.Properties, input.DelaySeconds, null), ct);
            return new(200, new { messageId, published }, new { queue = name, messageId, published, bodyBytes = System.Text.Encoding.UTF8.GetByteCount(input.Body!) });
        }
        catch (JobExecutionException e) { return AdminOutcome.Error(e.Code == "dbqueue_unknown_queue" ? 404 : 400, e.Code); }
    }
}

public static class DbQueueEndpoints
{
    /// <summary>Operator actions; they live outside the Admin-only <c>/api/queues</c> prefix on purpose.</summary>
    public static readonly IReadOnlyList<string> OperatorRoutes =
        ["/queue-ops/{name}/messages", "/queue-ops/{name}/deadletters/{id:guid}/requeue", "/queue-ops/{name}/deadletters/{id:guid}",
         "/queue-ops/{name}/deadletters/requeue-all", "/queue-ops/{name}/deadletters"];

    private static IResult Send(AdminOutcome outcome, HttpContext http)
    {
        if (outcome.Audit is not null) http.Items["RunnerAudit"] = outcome.Audit;
        return outcome.Status == 204 ? Results.NoContent() : Results.Json(outcome.Body, statusCode: outcome.Status);
    }

    public static void MapDbQueue(this RouteGroupBuilder api)
    {
        var queues = api.MapGroup("/queues");
        queues.MapGet("/", (int? page, DbQueueAdmin admin, CancellationToken ct) => admin.ListAsync(page ?? 0, ct));
        queues.MapPost("/", async (QueueInput input, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.CreateQueueAsync(input, ct), http));
        queues.MapPut("/{name}", async (string name, QueueSettings input, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.UpdateQueueAsync(name, input, ct), http));
        queues.MapDelete("/{name}", async (string name, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.DeleteQueueAsync(name, ct), http));
        queues.MapGet("/{name}/stats", async (string name, DbQueueAdmin admin, CancellationToken ct) =>
            await admin.StatsAsync(name, ct) is { } view ? Results.Ok(view) : Results.NotFound());
        queues.MapGet("/{name}/subscriptions", async (string name, DbQueueAdmin admin, CancellationToken ct) =>
            await admin.SubscriptionsAsync(name, ct) is { } list ? Results.Ok(list) : Results.NotFound());
        queues.MapPost("/{name}/subscriptions", async (string name, SubscriptionInput input, DbQueueAdmin admin, HttpContext http, CancellationToken ct) =>
            Send(await admin.CreateSubscriptionAsync(name, input, ct), http));
        queues.MapDelete("/{name}/subscriptions/{subscription}", async (string name, string subscription, DbQueueAdmin admin, HttpContext http, CancellationToken ct) =>
            Send(await admin.DeleteSubscriptionAsync(name, subscription, ct), http));
        // Body previews are shown to Operators and Admins only.
        queues.MapGet("/{name}/deadletters", async (string name, int? page, DbQueueAdmin admin, HttpContext http, CancellationToken ct) =>
            await admin.DeadLettersAsync(name, page ?? 0, http.User.IsInRole("Operator"), ct) is { } list ? Results.Ok(list) : Results.NotFound());

        api.MapPost(OperatorRoutes[0], async (string name, TestSendInput input, DbQueueAdmin admin, HttpContext http, CancellationToken ct) =>
            Send(input.Body is null ? AdminOutcome.Error(400, "body is required") : await admin.TestSendAsync(name, input, ct), http));
        api.MapPost(OperatorRoutes[1], async (string name, Guid id, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.RequeueAsync(name, id, ct), http));
        api.MapDelete(OperatorRoutes[2], async (string name, Guid id, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.DeleteDeadLetterAsync(name, id, ct), http));
        api.MapPost(OperatorRoutes[3], async (string name, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.RequeueAllAsync(name, ct), http));
        api.MapDelete(OperatorRoutes[4], async (string name, DbQueueAdmin admin, HttpContext http, CancellationToken ct) => Send(await admin.PurgeDeadLettersAsync(name, ct), http));
    }
}
