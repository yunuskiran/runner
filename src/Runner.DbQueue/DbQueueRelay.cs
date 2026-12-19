using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
using Runner.Engine.Packaging;
namespace Runner.DbQueue;

/// <summary>
/// Push delivery for topics, in two bounded, atomic steps: fan-out copies a published message once per existing
/// subscription; delivery turns each copy of an enabled subscription into one job and deletes the copy in the same
/// transaction. Session topics keep one job in flight per subscription and session, in send order.
/// </summary>
public sealed class DbQueueRelay(IDbContextFactory<RunnerDb> factory, DbQueueWork work, IEnumerable<IJobPayloadValidator> validators,
    IOptions<RunnerOptions>? runner = null, IOptions<PackageOptions>? packages = null)
{
    public const string KeyPrefix = "dbqueue:";
    public const string FlowJobType = "runner.flow";
    private readonly IJobPayloadValidator[] validators = validators.ToArray();
    private readonly bool packagesEnabled = packages?.Value.Enabled ?? true;

    public async Task<int> FanOutAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!await db.Set<DbQueueMessage>().AnyAsync(m => m.SubscriptionId == null && m.State == DbQueueStates.Ready && m.VisibleUtc <= now &&
                db.Set<DbQueueEntity>().Any(q => q.Name == m.QueueName && q.Kind == DbQueueKinds.Topic && q.Enabled), ct)) return 0;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var messages = await TopicMessagesAsync(db, now, ct);
        if (messages.Count == 0) return 0;
        var topics = messages.Select(x => x.QueueName).Distinct().ToArray();
        var subscriptions = (await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => topics.Contains(x.QueueName)).ToListAsync(ct))
            .ToLookup(x => x.QueueName);
        var expired = new List<long>();
        foreach (var message in messages)
        {
            if (message.ExpiresUtc <= now) { expired.Add(message.SequenceNumber); continue; }
            // SQL Server does not promise IDENTITY order within one batched insert; save per message so copies keep send order.
            if (db.Database.IsSqlServer()) await db.SaveChangesAsync(ct);
            foreach (var subscription in subscriptions[message.QueueName])
                db.Add(new DbQueueMessage
                {
                    QueueName = message.QueueName, SubscriptionId = subscription.Id, MessageId = message.MessageId, CorrelationId = message.CorrelationId,
                    SessionId = message.SessionId, Body = message.Body, PropertiesJson = message.PropertiesJson, State = DbQueueStates.Ready,
                    EnqueuedUtc = message.EnqueuedUtc, VisibleUtc = message.VisibleUtc, ExpiresUtc = message.ExpiresUtc
                });
        }
        var fanned = messages.Select(x => x.SequenceNumber).Except(expired).ToList();
        await db.Set<DbQueueMessage>().Where(x => fanned.Contains(x.SequenceNumber) && x.State == DbQueueStates.Ready && x.SubscriptionId == null).ExecuteDeleteAsync(ct);
        if (expired.Count > 0)
            await db.Set<DbQueueMessage>().Where(x => expired.Contains(x.SequenceNumber) && x.State == DbQueueStates.Ready)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.DeadLetter).SetProperty(x => x.DeadLetterReason, "expired"), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        work.Pulse();
        return messages.Count;
    }

    public async Task<int> DeliverAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Idle check first: no write (admission lock) unless deliverable copies exist.
        if (!await DeliverableQuery(db, now).AnyAsync(ct)) return 0;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        var copies = await CopiesAsync(db, now, ct);
        // Create as many jobs as fit; expired and rejected copies use no capacity.
        var free = copies.Count == 0 ? 0 : await Admission.FreeCapacityAsync(db, runner?.Value.MaxPendingJobs ?? 100000, ct);
        if (free == 0) return 0;
        var subscriptionIds = copies.Select(x => x.SubscriptionId!.Value).Distinct().ToArray();
        var subscriptions = await db.Set<DbQueueSubscription>().AsNoTracking().Where(x => subscriptionIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var queueNames = copies.Select(x => x.QueueName).Distinct().ToArray();
        var queues = await db.Set<DbQueueEntity>().AsNoTracking().Where(x => queueNames.Contains(x.Name)).ToDictionaryAsync(x => x.Name, ct);
        var packageIds = subscriptions.Values.Where(x => x.PackageId is not null).Select(x => x.PackageId!).Distinct().ToArray();
        var channels = await db.PluginChannels.AsNoTracking().Where(x => packageIds.Contains(x.PackageId)).ToDictionaryAsync(x => x.PackageId, ct);
        var progressed = 0; var created = 0;
        var sessionsTaken = new HashSet<(Guid, string)>();
        foreach (var copy in copies)
        {
            var subscription = subscriptions[copy.SubscriptionId!.Value];
            if (copy.ExpiresUtc <= now) { await DeadLetterCopyAsync(db, copy, "expired", ct); progressed++; continue; }
            if (created == free) continue; // Full: later copies can still expire or be rejected, but get no job this cycle.
            var target = Target(subscription, copy, channels);
            if (target is null) continue; // Package channel without an active version: hold until one is activated.
            var (type, payload, packageId, version) = target.Value;
            if (await RejectionAsync(db, type, payload, ct) is { } rejection)
            {
                await DeadLetterCopyAsync(db, copy, ("target_rejected: " + rejection)[..Math.Min(DbQueueLimits.MaxReasonLength, 17 + rejection.Length)], ct);
                progressed++; continue;
            }
            var job = new Job { CreatedUtc = now, AvailableUtc = now, Type = type, Payload = payload, PackageId = packageId, PackageVersion = version,
                MaxAttempts = subscription.MaxAttempts, IdempotencyKey = $"{KeyPrefix}{subscription.Id:N}:{copy.Id:N}" };
            Admission.SetOrder(job);
            if (queues[copy.QueueName].RequiresSession && copy.SessionId is { } session)
            {
                if (!sessionsTaken.Add((subscription.Id, session))) continue; // An earlier copy of this session is in this batch.
                if (!await TakeSessionAsync(factory, db, copy.QueueName, subscription.Id, session, job.Id, now, ct)) continue;
            }
            db.Jobs.Add(job); created++;
            await db.Set<DbQueueMessage>().Where(x => x.SequenceNumber == copy.SequenceNumber).ExecuteDeleteAsync(ct);
            progressed++;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return progressed;
    }

    private IQueryable<DbQueueMessage> DeliverableQuery(RunnerDb db, DateTime now) =>
        db.Set<DbQueueMessage>().FromSql(CopiesSql(db, now, locked: false, packagesEnabled));

    private (string Type, string Payload, string? PackageId, string? Version)? Target(DbQueueSubscription subscription, DbQueueMessage copy,
        IReadOnlyDictionary<string, PluginChannel> channels)
    {
        var delivery = Delivery(subscription, copy);
        if (subscription.TargetKind == "flow")
            return (FlowJobType, new JsonObject { ["flow"] = subscription.FlowName, ["version"] = subscription.FlowVersion, ["input"] = delivery }.ToJsonString(), null, null);
        if (subscription.PackageId is { } packageId)
        {
            if (!channels.TryGetValue(packageId, out var channel) || channel.ActiveVersion is null) return null;
            var request = new PluginRequest(packageId, channel.ActiveVersion, JsonSerializer.SerializeToElement(delivery));
            return (PackageJobHandler.JobType, JsonSerializer.Serialize(request, JsonSerializerOptions.Web), packageId, channel.ActiveVersion);
        }
        return (subscription.JobType!, delivery.ToJsonString(), null, null);
    }

    /// <summary>The session of a delivery job, read from its payload (job, flow input or package request).</summary>
    internal static string? DeliverySessionId(Job job)
    {
        using var document = JsonDocument.Parse(job.Payload);
        var root = document.RootElement;
        var delivery = job.Type == FlowJobType ? root.GetProperty("input") : job.Type == PackageJobHandler.JobType ? root.GetProperty("payload") : root;
        return delivery.TryGetProperty("sessionId", out var session) && session.ValueKind == JsonValueKind.String ? session.GetString() : null;
    }

    /// <summary>The job payload a subscriber receives (see <c>DbQueueDelivery</c> in the abstractions package).</summary>
    internal static JsonObject Delivery(DbQueueSubscription subscription, DbQueueMessage copy) => new()
    {
        ["queue"] = copy.QueueName, ["subscription"] = subscription.Name, ["messageId"] = copy.MessageId, ["correlationId"] = copy.CorrelationId,
        ["sessionId"] = copy.SessionId, ["sequenceNumber"] = copy.SequenceNumber,
        ["properties"] = copy.PropertiesJson is null ? new JsonObject() : JsonNode.Parse(copy.PropertiesJson), ["body"] = copy.Body,
        ["enqueuedUtc"] = DateTime.SpecifyKind(copy.EnqueuedUtc, DateTimeKind.Utc)
    };

    private async Task<string?> RejectionAsync(RunnerDb db, string type, string payload, CancellationToken ct)
    {
        foreach (var validator in validators.Where(x => x.Handles(type)))
        {
            using var document = JsonDocument.Parse(payload);
            if (await validator.ValidateAsync(type, document.RootElement, db, ct) is { } error) return error;
        }
        return null;
    }

    private static Task DeadLetterCopyAsync(RunnerDb db, DbQueueMessage copy, string reason, CancellationToken ct) =>
        db.Set<DbQueueMessage>().Where(x => x.SequenceNumber == copy.SequenceNumber)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.DeadLetter).SetProperty(x => x.DeadLetterReason, reason), ct);

    /// <summary>Claims the session for one in-flight job; a previous job frees it once it is terminal (or gone).</summary>
    internal static async Task<bool> TakeSessionAsync(IDbContextFactory<RunnerDb> factory, RunnerDb db, string queue, Guid subscription, string session, Guid jobId, DateTime now, CancellationToken ct)
    {
        var key = subscription.ToString("N");
        if (!await db.Set<DbQueueSessionRow>().AnyAsync(x => x.QueueName == queue && x.SubscriptionId == key && x.SessionId == session, ct))
        {
            var row = new DbQueueSessionRow { QueueName = queue, SubscriptionId = key, SessionId = session, UpdatedUtc = now };
            if (db.Database.IsSqlite())
            {
                // Single writer: create it inside this transaction (a second connection would wait on our write lock).
                db.Add(row); await db.SaveChangesAsync(ct); db.Entry(row).State = EntityState.Detached;
            }
            else
            {
                // A concurrent relay may create the same row; insert it on its own connection so a conflict cannot abort this transaction.
                await using var create = await factory.CreateDbContextAsync(ct);
                create.Add(row);
                try { await create.SaveChangesAsync(ct); } catch (DbUpdateException) { }
            }
        }
        // Free means no job in flight: a terminal delivery clears it in its completion transaction, and maintenance clears jobs
        // that ended another way. The update does not read Jobs, so it cannot wait on a completing job's row while holding
        // this session row (the completion updates this row next: opposite lock order).
        return await db.Set<DbQueueSessionRow>().Where(x => x.QueueName == queue && x.SubscriptionId == key && x.SessionId == session && x.InFlightJobId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InFlightJobId, jobId).SetProperty(x => x.UpdatedUtc, now), ct) == 1;
    }

    private static Task<List<DbQueueMessage>> TopicMessagesAsync(RunnerDb db, DateTime now, CancellationToken ct)
    {
        var set = db.Set<DbQueueMessage>();
        if (db.Database.IsNpgsql())
            return set.FromSql($"SELECT m.* FROM \"DbQueueMessages\" m WHERE m.\"SubscriptionId\" IS NULL AND m.\"State\" = 'Ready' AND m.\"VisibleUtc\" <= {now} AND m.\"QueueName\" IN (SELECT q.\"Name\" FROM \"DbQueues\" q WHERE q.\"Kind\" = 'topic' AND q.\"Enabled\") ORDER BY m.\"SequenceNumber\" LIMIT 100 FOR UPDATE OF m SKIP LOCKED").AsNoTracking().ToListAsync(ct);
        if (db.Database.IsSqlServer())
            return set.FromSql($"SELECT TOP (100) m.* FROM [dbo].[DbQueueMessages] m WITH (UPDLOCK, READPAST, ROWLOCK) WHERE m.[SubscriptionId] IS NULL AND m.[State] = N'Ready' AND m.[VisibleUtc] <= {now} AND m.[QueueName] IN (SELECT q.[Name] FROM [dbo].[DbQueues] q WHERE q.[Kind] = N'topic' AND q.[Enabled] = 1) ORDER BY m.[SequenceNumber]").AsNoTracking().ToListAsync(ct);
        // SQLite is single-node with one relay per process.
        return set.Where(m => m.SubscriptionId == null && m.State == DbQueueStates.Ready && m.VisibleUtc <= now &&
                db.Set<DbQueueEntity>().Any(q => q.Name == m.QueueName && q.Kind == DbQueueKinds.Topic && q.Enabled))
            .OrderBy(m => m.SequenceNumber).Take(DbQueueLimits.MaxBatch).AsNoTracking().ToListAsync(ct);
    }

    /// <summary>
    /// Deliverable copies, oldest first: enabled subscriptions whose target can run now (a package subscription needs an
    /// active version), and for session topics only the oldest Ready copy of each (subscription, session) whose session has
    /// no job in flight. Held copies are filtered in SQL so a busy session or a held subscription cannot fill the batch
    /// and stall other subscriptions. The SQL text is static; <c>now</c> is the only parameter.
    /// </summary>
    private Task<List<DbQueueMessage>> CopiesAsync(RunnerDb db, DateTime now, CancellationToken ct) =>
        db.Set<DbQueueMessage>().FromSql(CopiesSql(db, now, locked: true, packagesEnabled)).AsNoTracking().ToListAsync(ct);

    private static FormattableString CopiesSql(RunnerDb db, DateTime now, bool locked, bool packagesEnabled)
    {
        var mssql = db.Database.IsSqlServer();
        var npgsql = db.Database.IsNpgsql();
        string T(string table) => mssql ? $"[dbo].[{table}]" : $"\"{table}\"";
        string C(string alias, string column) => mssql ? $"{alias}.[{column}]" : $"{alias}.\"{column}\"";
        string Str(string value) => mssql ? $"N'{value}'" : $"'{value}'";
        string True(string expression) => npgsql ? expression : expression + " = 1";
        // Session rows key topic sessions by the subscription ID in "N" format (32 lowercase hex digits).
        var subscriptionKey = npgsql ? "replace(m.\"SubscriptionId\"::text, '-', '')"
            : mssql ? "LOWER(REPLACE(CONVERT(nvarchar(36), m.[SubscriptionId]), N'-', N''))"
            : "lower(replace(m.\"SubscriptionId\", '-', ''))";
        var where =
            $" WHERE {C("m", "State")} = {Str(DbQueueStates.Ready)} AND {C("m", "VisibleUtc")} <= {{0}}" +
            $" AND {C("m", "SubscriptionId")} IN (SELECT {C("s", "Id")} FROM {T("DbQueueSubscriptions")} s WHERE {True(C("s", "Enabled"))}" +
            // Packages:Enabled=false holds package subscriptions, as schedule dispatch does.
            (packagesEnabled
                ? $" AND ({C("s", "PackageId")} IS NULL OR EXISTS (SELECT 1 FROM {T("PluginChannels")} c WHERE {C("c", "PackageId")} = {C("s", "PackageId")} AND {C("c", "ActiveVersion")} IS NOT NULL AND {True(C("c", "Enabled"))})))"
                : $" AND {C("s", "PackageId")} IS NULL)") +
            $" AND ({C("m", "SessionId")} IS NULL" +
            $" OR NOT EXISTS (SELECT 1 FROM {T("DbQueues")} q WHERE {C("q", "Name")} = {C("m", "QueueName")} AND {True(C("q", "RequiresSession"))})" +
            $" OR (NOT EXISTS (SELECT 1 FROM {T("DbQueueMessages")} p WHERE {C("p", "SubscriptionId")} = {C("m", "SubscriptionId")} AND {C("p", "SessionId")} = {C("m", "SessionId")}" +
            $" AND {C("p", "State")} = {Str(DbQueueStates.Ready)} AND {C("p", "SequenceNumber")} < {C("m", "SequenceNumber")})" +
            $" AND NOT EXISTS (SELECT 1 FROM {T("DbQueueSessions")} r WHERE {C("r", "QueueName")} = {C("m", "QueueName")} AND {C("r", "SubscriptionId")} = {subscriptionKey}" +
            $" AND {C("r", "SessionId")} = {C("m", "SessionId")} AND {C("r", "InFlightJobId")} IS NOT NULL)))";
        var sql = !locked ? $"SELECT m.* FROM {T("DbQueueMessages")} m{where}"
            : npgsql ? $"SELECT m.* FROM {T("DbQueueMessages")} m{where} ORDER BY {C("m", "SequenceNumber")} LIMIT {DbQueueLimits.MaxBatch} FOR UPDATE OF m SKIP LOCKED"
            : mssql ? $"SELECT TOP ({DbQueueLimits.MaxBatch}) m.* FROM {T("DbQueueMessages")} m WITH (UPDLOCK, READPAST, ROWLOCK){where} ORDER BY {C("m", "SequenceNumber")}"
            // SQLite is single-node with one relay per process.
            : $"SELECT m.* FROM {T("DbQueueMessages")} m{where} ORDER BY {C("m", "SequenceNumber")} LIMIT {DbQueueLimits.MaxBatch}";
        return FormattableStringFactory.Create(sql, now);
    }

    /// <summary>In the completion transaction of a delivery job: a terminal outcome frees its session for the next message.</summary>
    internal static async Task ReleaseInFlightAsync(RunnerDb db, Job job, CancellationToken ct)
    {
        // Read, then update by key: see DbQueueSessions.KeysAsync.
        foreach (var key in await DbQueueSessions.KeysAsync(db.Set<DbQueueSessionRow>().Where(x => x.InFlightJobId == job.Id), ct))
            await DbQueueSessions.ByKey(db, key).Where(x => x.InFlightJobId == job.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.InFlightJobId, (Guid?)null), ct);
    }

    /// <summary>Bounded: frees sessions whose in-flight job ended by another path (cancel, expiry, retention).</summary>
    internal static async Task<int> MaintainAsync(RunnerDb db, CancellationToken ct)
    {
        var stale = await db.Set<DbQueueSessionRow>().AsNoTracking().Where(x => x.InFlightJobId != null && !db.Jobs.Any(j => j.Id == x.InFlightJobId &&
                j.State != JobState.Succeeded && j.State != JobState.DeadLetter && j.State != JobState.Cancelled))
            .OrderBy(x => x.InFlightJobId).Select(x => x.InFlightJobId).Take(DbQueueLimits.MaxBatch).ToListAsync(ct);
        return stale.Count == 0 ? 0 : await db.Set<DbQueueSessionRow>().Where(x => stale.Contains(x.InFlightJobId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InFlightJobId, (Guid?)null), ct);
    }
}
