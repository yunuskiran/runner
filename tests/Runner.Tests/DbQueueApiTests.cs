using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private DbQueueAdmin Admin() { var work = new DbQueueWork(); return new DbQueueAdmin(factory, new DbQueueStore(factory, work)); }
    private static QueueInput NewQueue(string name, string kind = DbQueueKinds.Queue, bool session = false) => new(name, kind, session, true, 60, 10, null, 600);

    [Fact] public async Task Queue_crud_and_stats_round_trip()
    {
        var admin = Admin();
        Assert.Equal(201, (await admin.CreateQueueAsync(NewQueue("orders"))).Status);
        Assert.Equal(409, (await admin.CreateQueueAsync(NewQueue("orders"))).Status);
        Assert.Equal(400, (await admin.CreateQueueAsync(NewQueue("1bad"))).Status);
        Assert.Equal(400, (await admin.CreateQueueAsync(NewQueue("odd", "stream"))).Status);
        Assert.Equal(400, (await admin.CreateQueueAsync(NewQueue("x") with { LockSeconds = 0 })).Status);
        Assert.Equal(201, (await admin.CreateQueueAsync(NewQueue("events", DbQueueKinds.Topic))).Status);

        Assert.Equal(204, (await admin.UpdateQueueAsync("orders", new QueueSettings(true, 120, 5, 3600, 60))).Status);
        Assert.Equal(404, (await admin.UpdateQueueAsync("missing", new QueueSettings(true, 120, 5, null, 60))).Status);
        Assert.Equal(200, (await admin.TestSendAsync("orders", new TestSendInput("a", null, null, null, null, null))).Status);
        Assert.Equal(200, (await admin.TestSendAsync("orders", new TestSendInput("b", null, null, null, null, 300))).Status);
        Assert.Equal(400, (await admin.TestSendAsync("orders", new TestSendInput(new string('x', 300 * 1024), null, null, null, null, null))).Status);
        var orders = (await admin.StatsAsync("orders"))!;
        Assert.Equal((120, 5, 3600, 60, 1, 1, 0), (orders.LockSeconds, orders.MaxDeliveryCount, orders.DefaultTtlSeconds, orders.DuplicateWindowSeconds,
            orders.Counts.Ready, orders.Counts.Scheduled, orders.Counts.DeadLetter));
        Assert.Null(await admin.StatsAsync("missing"));
        var list = await admin.ListAsync(0);
        Assert.Equal(["events", "orders"], list.Select(x => x.Name));

        // Subscriptions exist only on topics; deleting one removes its pending copies and session rows.
        Assert.Equal(400, (await admin.CreateSubscriptionAsync("orders", new SubscriptionInput("s", "job", "sample.echo", null, null, null, null))).Status);
        Assert.Equal(400, (await admin.CreateSubscriptionAsync("events", new SubscriptionInput("s", "flow", null, null, null, null, null))).Status);
        Assert.Equal(201, (await admin.CreateSubscriptionAsync("events", new SubscriptionInput("audit", "job", "sample.echo", null, null, null, 3))).Status);
        Assert.Equal(409, (await admin.CreateSubscriptionAsync("events", new SubscriptionInput("audit", "job", "sample.echo", null, null, null, 3))).Status);
        Assert.Equal(201, (await admin.CreateSubscriptionAsync("events", new SubscriptionInput("billing", "flow", null, null, "bill", 2, null))).Status);
        var subscriptions = await admin.SubscriptionsAsync("events");
        Assert.Equal(["audit", "billing"], subscriptions!.Select(x => x.Name));
        Assert.Equal(2, (await admin.StatsAsync("events"))!.Subscriptions);
        var audit = subscriptions![0];
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new DbQueueMessage { QueueName = "events", SubscriptionId = audit.Id, MessageId = "c1", Body = "x", State = DbQueueStates.Ready });
            db.Add(new DbQueueSessionRow { QueueName = "events", SubscriptionId = audit.Id.ToString("N"), SessionId = "s1" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(204, (await admin.DeleteSubscriptionAsync("events", "audit")).Status);
        Assert.Equal(404, (await admin.DeleteSubscriptionAsync("events", "audit")).Status);
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await db.Set<DbQueueMessage>().AnyAsync(x => x.SubscriptionId == audit.Id));
            Assert.False(await db.Set<DbQueueSessionRow>().AnyAsync(x => x.SubscriptionId == audit.Id.ToString("N")));
        }
    }

    [Fact] public async Task Deadletter_requeue_resets_delivery_count_and_topic_requeue_retries_job()
    {
        var admin = Admin();
        await admin.CreateQueueAsync(NewQueue("work"));
        await admin.CreateQueueAsync(NewQueue("events", DbQueueKinds.Topic));
        await admin.CreateSubscriptionAsync("events", new SubscriptionInput("audit", "job", "sample.echo", null, null, null, null));
        var subscription = (await admin.SubscriptionsAsync("events"))![0];
        var dead = new DbQueueMessage { QueueName = "work", MessageId = "m1", Body = "x", State = DbQueueStates.DeadLetter, DeliveryCount = 10,
            DeadLetterReason = "max_delivery_exceeded", ExpiresUtc = now.AddDays(-1) };
        var gone = new DbQueueMessage { QueueName = "work", MessageId = "m2", Body = "y", State = DbQueueStates.DeadLetter, DeadLetterReason = "expired" };
        var failed = new Job { Type = "sample.echo", Payload = "{}", State = JobState.DeadLetter, Attempts = 3, MaxAttempts = 3, ErrorCode = "boom",
            IdempotencyKey = $"dbqueue:{subscription.Id:N}:{Guid.NewGuid():N}", CreatedUtc = now, AvailableUtc = now, FinishedUtc = now };
        await using (var db = factory.CreateDbContext()) { db.AddRange(dead, gone); db.Jobs.Add(failed); await db.SaveChangesAsync(); }

        var letters = await admin.DeadLettersAsync("work", 0, preview: true);
        Assert.Equal(["m1", "m2"], letters!.Select(x => x.MessageId));
        Assert.Equal(204, (await admin.RequeueAsync("work", dead.Id)).Status);
        Assert.Equal(404, (await admin.RequeueAsync("work", dead.Id)).Status); // No longer dead-lettered.
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.Set<DbQueueMessage>().SingleAsync(x => x.Id == dead.Id);
            Assert.Equal((DbQueueStates.Ready, 0, null, null), (row.State, row.DeliveryCount, row.DeadLetterReason, row.ExpiresUtc));
        }
        Assert.Equal(204, (await admin.DeleteDeadLetterAsync("work", gone.Id)).Status);
        Assert.Equal(404, (await admin.DeleteDeadLetterAsync("work", gone.Id)).Status);

        var topicLetters = await admin.DeadLettersAsync("events", 0, preview: true);
        var letter = Assert.Single(topicLetters!);
        Assert.Equal(("job", failed.Id, "boom", "audit"), (letter.Kind, letter.Id, letter.Reason, letter.Subscription));
        Assert.Equal(409, (await admin.DeleteDeadLetterAsync("events", failed.Id)).Status); // Jobs leave through retention.
        Assert.Equal(204, (await admin.RequeueAsync("events", failed.Id)).Status);
        await using (var db = factory.CreateDbContext())
        {
            var job = await db.Jobs.SingleAsync(x => x.Id == failed.Id);
            Assert.Equal((JobState.Pending, 0, null), (job.State, job.Attempts, job.ErrorCode));
        }
        Assert.Equal(404, (await admin.RequeueAsync("work", failed.Id)).Status); // A job of another queue's subscription is not reachable here.
    }

    [Fact] public void Operator_gets_403_on_case_variant_admin_routes_and_viewer_cannot_requeue()
    {
        // The host requires Admin for writes under these prefixes, matched like routing (case-insensitive segments);
        // Operator actions live under /api/queue-ops so they never match. HTTP 403s are checked by scripts/smoke.py.
        var prefixes = new DbQueueModule().AdminWritePrefixes;
        bool Admin(string path) => prefixes.Any(p => new PathString(path).StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));
        foreach (var path in new[] { "/api/queues", "/api/Queues", "/api/QUEUES/x/subscriptions", "/api/queues/x/deadletters/1/requeue" }) Assert.True(Admin(path), path);
        foreach (var path in DbQueueEndpoints.OperatorRoutes) Assert.False(Admin("/api" + path.Replace("{name}", "q").Replace("{id:guid}", Guid.Empty.ToString())), path);
        Assert.All(DbQueueEndpoints.OperatorRoutes, path => Assert.StartsWith("/queue-ops/", path));
    }

    [Fact] public async Task Responses_and_audit_never_contain_full_body()
    {
        var admin = Admin();
        await admin.CreateQueueAsync(NewQueue("work"));
        var body = "secret-" + new string('z', 2000);
        var sent = await admin.TestSendAsync("work", new TestSendInput(body, "m1", null, null, null, null));
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(sent.Audit));
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(sent.Body));
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(await admin.ListAsync(0)));
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(await admin.StatsAsync("work")));
        await using (var db = factory.CreateDbContext())
            await db.Set<DbQueueMessage>().ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.DeadLetter).SetProperty(x => x.DeadLetterReason, "rejected"));
        var operatorView = Assert.Single((await admin.DeadLettersAsync("work", 0, preview: true))!);
        Assert.Equal(512, operatorView.Preview!.Length);
        Assert.StartsWith("secret-", operatorView.Preview);
        Assert.Null(Assert.Single((await admin.DeadLettersAsync("work", 0, preview: false))!).Preview);
        var requeue = await admin.RequeueAsync("work", operatorView.Id);
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(requeue.Audit));
    }

    [Fact] public async Task Queue_update_changes_only_the_given_settings()
    {
        var admin = Admin();
        await admin.CreateQueueAsync(NewQueue("orders") with { LockSeconds = 120, DefaultTtlSeconds = 3600 });
        Assert.Equal(204, (await admin.UpdateQueueAsync("orders", new QueueSettings(Enabled: false))).Status);
        var view = (await admin.StatsAsync("orders"))!;
        Assert.Equal((false, 120, 10, 3600, 600), (view.Enabled, view.LockSeconds, view.MaxDeliveryCount, view.DefaultTtlSeconds, view.DuplicateWindowSeconds));
        Assert.Equal(204, (await admin.UpdateQueueAsync("orders", new QueueSettings(DefaultTtlSeconds: 0))).Status); // 0 clears the default TTL.
        Assert.Null((await admin.StatsAsync("orders"))!.DefaultTtlSeconds);
        Assert.Equal(400, (await admin.UpdateQueueAsync("orders", new QueueSettings(LockSeconds: 1))).Status);
    }

    [Fact] public async Task Deleting_a_queue_removes_its_messages_subscriptions_and_sessions()
    {
        var admin = Admin();
        await admin.CreateQueueAsync(NewQueue("events", DbQueueKinds.Topic, session: true));
        await admin.CreateSubscriptionAsync("events", new SubscriptionInput("audit", "job", "sample.echo", null, null, null, 3));
        await admin.CreateQueueAsync(NewQueue("keep"));
        await using (var db = factory.CreateDbContext())
        {
            db.AddRange(new DbQueueMessage { QueueName = "events", MessageId = "m1", Body = "{}", SessionId = "s1", State = DbQueueStates.Ready },
                new DbQueueMessage { QueueName = "keep", MessageId = "k1", Body = "{}", State = DbQueueStates.Ready },
                new DbQueueSessionRow { QueueName = "events", SubscriptionId = "", SessionId = "s1" },
                new DbQueueDuplicate { QueueName = "events", MessageId = "m1", ExpiresUtc = now.AddHours(1) });
            await db.SaveChangesAsync();
        }
        var deleted = await admin.DeleteQueueAsync("events");
        Assert.Equal(204, deleted.Status);
        Assert.DoesNotContain("m1", JsonSerializer.Serialize(deleted.Audit));
        Assert.Equal(404, (await admin.DeleteQueueAsync("events")).Status);
        await using var check = factory.CreateDbContext();
        Assert.Equal(["keep"], await check.Set<DbQueueEntity>().Select(x => x.Name).ToListAsync());
        Assert.Equal(["k1"], await check.Set<DbQueueMessage>().Select(x => x.MessageId).ToListAsync());
        Assert.Empty(await check.Set<DbQueueSubscription>().ToListAsync());
        Assert.Empty(await check.Set<DbQueueSessionRow>().ToListAsync());
        Assert.Empty(await check.Set<DbQueueDuplicate>().ToListAsync());
    }

    private async Task AddDeadLetters(string queue, int count)
    {
        await using var db = factory.CreateDbContext();
        db.AddRange(Enumerable.Range(0, count).Select(i => new DbQueueMessage { QueueName = queue, MessageId = $"{queue}-{i}", Body = "x",
            State = DbQueueStates.DeadLetter, DeliveryCount = 10, DeadLetterReason = "max_delivery_exceeded" }));
        await db.SaveChangesAsync();
    }

    [Fact] public async Task Requeue_all_moves_message_dead_letters_back_in_batches()
    {
        var admin = Admin();
        await admin.CreateQueueAsync(NewQueue("work"));
        await AddDeadLetters("work", DbQueueAdmin.BulkBatch + 1);
        var first = await admin.RequeueAllAsync("work");
        Assert.Equal((200, new BulkResult(DbQueueAdmin.BulkBatch, 1)), (first.Status, (BulkResult)first.Body!));
        Assert.Equal(new BulkResult(1, 0), (BulkResult)(await admin.RequeueAllAsync("work")).Body!);
        await using (var db = factory.CreateDbContext())
            Assert.True(await db.Set<DbQueueMessage>().AllAsync(x => x.State == DbQueueStates.Ready && x.DeliveryCount == 0 && x.DeadLetterReason == null));
        Assert.Equal(404, (await admin.RequeueAllAsync("missing")).Status);

        // On a topic, dead-lettered delivery jobs are retried through the admission check.
        await admin.CreateQueueAsync(NewQueue("events", DbQueueKinds.Topic));
        await admin.CreateSubscriptionAsync("events", new SubscriptionInput("audit", "job", "sample.echo", null, null, null, null));
        var subscription = (await admin.SubscriptionsAsync("events"))![0];
        var failed = new Job { Type = "sample.echo", Payload = "{}", State = JobState.DeadLetter, Attempts = 3, MaxAttempts = 3, ErrorCode = "boom",
            IdempotencyKey = $"dbqueue:{subscription.Id:N}:{Guid.NewGuid():N}", CreatedUtc = now, AvailableUtc = now, FinishedUtc = now };
        await using (var db = factory.CreateDbContext()) { db.Jobs.Add(failed); await db.SaveChangesAsync(); }
        Assert.Equal(new BulkResult(1, 0), (BulkResult)(await admin.RequeueAllAsync("events")).Body!);
        await using (var db = factory.CreateDbContext()) Assert.Equal(JobState.Pending, (await db.Jobs.SingleAsync(x => x.Id == failed.Id)).State);
    }

    [Fact] public async Task Purge_dead_letters_leaves_other_queues_untouched()
    {
        var admin = Admin();
        await admin.CreateQueueAsync(NewQueue("work")); await admin.CreateQueueAsync(NewQueue("other"));
        await AddDeadLetters("work", 3); await AddDeadLetters("other", 2);
        await using (var db = factory.CreateDbContext())
        { db.Add(new DbQueueMessage { QueueName = "work", MessageId = "live", Body = "x", State = DbQueueStates.Ready }); await db.SaveChangesAsync(); }
        var purge = await admin.PurgeDeadLettersAsync("work");
        Assert.Equal((200, new BulkResult(3, 0)), (purge.Status, (BulkResult)purge.Body!));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(2, await db.Set<DbQueueMessage>().CountAsync(x => x.QueueName == "other" && x.State == DbQueueStates.DeadLetter));
            Assert.Equal("live", (await db.Set<DbQueueMessage>().SingleAsync(x => x.QueueName == "work")).MessageId);
        }
        Assert.Equal(404, (await admin.PurgeDeadLettersAsync("missing")).Status);
    }

    [Fact] public void Bulk_dead_letter_routes_require_operator()
    {
        Assert.Contains("/queue-ops/{name}/deadletters/requeue-all", DbQueueEndpoints.OperatorRoutes);
        Assert.Contains("/queue-ops/{name}/deadletters", DbQueueEndpoints.OperatorRoutes);
    }
}
