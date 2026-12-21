using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private DbQueueRelay Relay(DbQueueWork? work = null) => new(factory, work ?? new DbQueueWork(), []);

    private async Task<Guid> Subscribe(string topic, string name, bool enabled = true, string? jobType = "echo", string? packageId = null, string? flow = null)
    {
        await using var db = factory.CreateDbContext();
        var subscription = new DbQueueSubscription { QueueName = topic, Name = name, Enabled = enabled, TargetKind = flow is null ? "job" : "flow",
            JobType = flow is null && packageId is null ? jobType : null, PackageId = packageId, FlowName = flow, FlowVersion = flow is null ? null : 1 };
        db.Add(subscription); await db.SaveChangesAsync();
        return subscription.Id;
    }

    private static async Task Drain(DbQueueRelay relay, DateTime at)
    {
        while (await relay.FanOutAsync(at, default) + await relay.DeliverAsync(at, default) > 0) { }
    }

    private async Task<List<Job>> DeliveryJobs()
    {
        await using var db = factory.CreateDbContext();
        return await db.Jobs.AsNoTracking().Where(x => x.IdempotencyKey!.StartsWith("dbqueue:")).OrderBy(x => x.CreatedUtc).ToListAsync();
    }

    [Fact] public async Task Topic_message_fans_out_to_each_existing_subscription_once()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        var a = await Subscribe("events", "a"); var b = await Subscribe("events", "b");
        await Publish("events", "m1");
        await Drain(Relay(), now); await Drain(Relay(), now);
        var jobs = await DeliveryJobs();
        Assert.Equal(new[] { $"{a:N}:m1", $"{b:N}:m1" }.Order(), jobs.Select(Delivery).Order());
        Assert.All(jobs, x => Assert.Equal("echo", x.Type));
        using var payload = JsonDocument.Parse(jobs[0].Payload);
        Assert.Equal(("events", "m1", "\"m1\""), (payload.RootElement.GetProperty("queue").GetString(), payload.RootElement.GetProperty("messageId").GetString(),
            payload.RootElement.GetProperty("body").GetString()));
        Assert.Empty(await Messages("events"));
    }

    [Fact] public async Task New_subscription_receives_only_later_messages()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        var a = await Subscribe("events", "a");
        await Publish("events", "m1"); await Drain(Relay(), now);
        var b = await Subscribe("events", "b");
        await Publish("events", "m2"); await Drain(Relay(), now);
        Assert.Equal(new[] { $"{a:N}:m1", $"{a:N}:m2", $"{b:N}:m2" }.Order(), (await DeliveryJobs()).Select(Delivery).Order());
    }

    [Fact] public async Task Disabled_subscription_holds_copies_until_enabled()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        var a = await Subscribe("events", "a", enabled: false);
        await Publish("events", "m1"); await Drain(Relay(), now);
        Assert.Empty(await DeliveryJobs());
        Assert.Equal(a, Assert.Single(await Messages("events")).SubscriptionId);
        await using (var db = factory.CreateDbContext()) await db.Set<DbQueueSubscription>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, true));
        await Drain(Relay(), now);
        Assert.Single(await DeliveryJobs());
    }

    /// <summary>"{subscription}:{messageId}" from the delivery key prefix and payload.</summary>
    private static string Delivery(Job job) => job.IdempotencyKey!.Split(':')[1] + ":" + JsonDocument.Parse(job.Payload).RootElement.GetProperty("messageId").GetString();

    [ServerFact] public async Task Concurrent_relays_create_exactly_one_job_per_subscription()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        for (var i = 0; i < 3; i++) await Subscribe("events", $"s{i}");
        for (var i = 0; i < 20; i++) await Publish("events", $"m{i}");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Drain(Relay(), now))));
        var keys = (await DeliveryJobs()).Select(Delivery).ToList();
        Assert.Equal(60, keys.Count);
        Assert.Equal(60, keys.Distinct().Count());
        Assert.Empty(await Messages("events"));
    }

    [Fact] public async Task Session_topic_delivers_next_message_only_after_previous_job_is_terminal()
    {
        await CreateQueue("events", DbQueueKinds.Topic, session: true);
        await Subscribe("events", "a");
        await Publish("events", "m1", session: "s1"); await Publish("events", "m2", session: "s1"); await Publish("events", "x1", session: "s2");
        var work = new DbQueueWork();
        var jobs = new JobStore(factory, participants: [new DbQueueParticipant(work)]);
        await Drain(Relay(work), now); await Drain(Relay(work), now);
        Assert.Equal(["m1", "x1"], (await DeliveryJobs()).Select(x => JsonDocument.Parse(x.Payload).RootElement.GetProperty("messageId").GetString()).Order());
        var first = (await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default))!;
        Assert.True(await jobs.CompleteAsync(first, now, "boom", default)); // A retry keeps its session in flight.
        await Drain(Relay(work), now);
        Assert.Equal(2, (await DeliveryJobs()).Count);
        await using (var db = factory.CreateDbContext())
            await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.AvailableUtc, now.AddSeconds(-1)));
        while (await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default) is { } next) Assert.True(await jobs.CompleteAsync(next, now, null, default));
        await Drain(Relay(work), now);
        Assert.Equal(["m1", "m2", "x1"], (await DeliveryJobs()).Select(x => JsonDocument.Parse(x.Payload).RootElement.GetProperty("messageId").GetString()).Order());
    }

    [Fact] public async Task Flow_and_package_subscriptions_enqueue_pinned_targets()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        await Subscribe("events", "flow", flow: "notify");
        await Subscribe("events", "plugin", packageId: "company.echo");
        await using (var db = factory.CreateDbContext())
        {
            db.PluginChannels.Add(new Runner.Engine.Packaging.PluginChannel { PackageId = "company.echo", ActiveVersion = "1.2.0", Enabled = true });
            await db.SaveChangesAsync();
        }
        await Publish("events", "m1"); await Drain(Relay(), now);
        var jobs = (await DeliveryJobs()).ToDictionary(x => x.Type);
        using var flow = JsonDocument.Parse(jobs["runner.flow"].Payload);
        Assert.Equal(("notify", 1, "m1"), (flow.RootElement.GetProperty("flow").GetString(), flow.RootElement.GetProperty("version").GetInt32(),
            flow.RootElement.GetProperty("input").GetProperty("messageId").GetString()));
        var plugin = jobs["runner.plugin"];
        Assert.Equal(("company.echo", "1.2.0"), (plugin.PackageId, plugin.PackageVersion));
        using var request = JsonDocument.Parse(plugin.Payload);
        Assert.Equal("m1", request.RootElement.GetProperty("payload").GetProperty("messageId").GetString());
    }

    private async Task PublishMany(string topic, int count, string prefix, string? session = null)
    {
        await using var db = factory.CreateDbContext();
        for (var i = 0; i < count; i++)
            db.Add(new DbQueueMessage { QueueName = topic, MessageId = $"{prefix}{i}", Body = "{}", State = DbQueueStates.Ready, SessionId = session,
                EnqueuedUtc = now.AddSeconds(-1), VisibleUtc = now.AddSeconds(-1) });
        await db.SaveChangesAsync();
    }

    private async Task<List<string?>> DeliveredIds() =>
        (await DeliveryJobs()).Select(x => JsonDocument.Parse(x.Payload).RootElement.GetProperty("messageId").GetString()).ToList();

    [Fact] public async Task Busy_session_backlog_does_not_block_other_subscriptions()
    {
        await CreateQueue("orders", DbQueueKinds.Topic, session: true);
        await Subscribe("orders", "a");
        await PublishMany("orders", 150, "hot", session: "customer-1");
        await Drain(Relay(), now);
        Assert.Equal(["hot0"], await DeliveredIds()); // One in flight; 149 copies wait behind it.
        await CreateQueue("events", DbQueueKinds.Topic);
        await Subscribe("events", "b");
        await Publish("events", "other"); await Drain(Relay(), now);
        Assert.Contains("other", await DeliveredIds());
    }

    [Fact] public async Task Held_package_subscription_does_not_block_other_subscriptions()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        await Subscribe("events", "plugin", packageId: "company.missing");
        await PublishMany("events", 150, "held");
        await Drain(Relay(), now);
        Assert.Empty(await DeliveryJobs());
        await CreateQueue("audit", DbQueueKinds.Topic);
        await Subscribe("audit", "b");
        await Publish("audit", "other"); await Drain(Relay(), now);
        Assert.Equal(["other"], await DeliveredIds());
    }

    [Fact] public async Task Topic_session_rows_are_removed_once_the_session_is_drained()
    {
        await CreateQueue("orders", DbQueueKinds.Topic, session: true);
        await Subscribe("orders", "a");
        await Publish("orders", "m1", session: "order-1");
        var work = new DbQueueWork();
        var jobs = new JobStore(factory, participants: [new DbQueueParticipant(work)]);
        await Drain(Relay(work), now);
        var job = (await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default))!;
        Assert.True(await jobs.CompleteAsync(job, now, null, default));
        await new DbQueueStore(factory, work).MaintainAsync(now, default);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.Set<DbQueueSessionRow>().ToListAsync());
    }

    [Fact] public async Task Relay_delivers_up_to_the_free_admission_capacity()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        await Subscribe("events", "a");
        await PublishMany("events", 150, "m");
        var relay = new DbQueueRelay(factory, new DbQueueWork(), [], Microsoft.Extensions.Options.Options.Create(new RunnerOptions { MaxPendingJobs = 50 }));
        await Drain(relay, now);
        Assert.Equal(50, (await DeliveryJobs()).Count);
    }

    [Fact] public async Task Disabled_package_channel_holds_copies()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        await Subscribe("events", "plugin", packageId: "company.echo");
        await using (var db = factory.CreateDbContext())
        {
            db.PluginChannels.Add(new Runner.Engine.Packaging.PluginChannel { PackageId = "company.echo", ActiveVersion = "1.2.0", Enabled = false });
            await db.SaveChangesAsync();
        }
        await Publish("events", "m1"); await Drain(Relay(), now);
        Assert.Empty(await DeliveryJobs());
        Assert.Single(await Messages("events"));
    }

    [Fact] public async Task Requeue_of_a_session_delivery_job_waits_for_its_session()
    {
        await CreateQueue("orders", DbQueueKinds.Topic, session: true);
        await Subscribe("orders", "a");
        await Publish("orders", "m1", session: "s1"); await Publish("orders", "m2", session: "s1");
        var work = new DbQueueWork();
        var jobs = new JobStore(factory, participants: [new DbQueueParticipant(work)]);
        await Drain(Relay(work), now);
        await using (var db = factory.CreateDbContext()) await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxAttempts, 1));
        var first = (await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default))!;
        Assert.True(await jobs.CompleteAsync(first, now, "boom", default)); // Dead-lettered: the session moves on to m2.
        await Drain(Relay(work), now);
        Assert.Equal(["m1", "m2"], (await DeliveredIds()).Order());
        var admin = Admin();
        Assert.Equal(409, (await admin.RequeueAsync("orders", first.Id)).Status);
        var second = (await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default))!;
        Assert.True(await jobs.CompleteAsync(second, now, null, default));
        Assert.Equal(204, (await admin.RequeueAsync("orders", first.Id)).Status);
        await using var check = factory.CreateDbContext();
        Assert.Equal(first.Id, (await check.Set<DbQueueSessionRow>().SingleAsync()).InFlightJobId);
    }

    [Fact] public async Task Requeue_all_skips_busy_sessions_and_retries_the_rest()
    {
        await CreateQueue("orders", DbQueueKinds.Topic, session: true);
        await Subscribe("orders", "a");
        await Publish("orders", "m1", session: "s1"); await Publish("orders", "m2", session: "s1"); await Publish("orders", "n1", session: "s2");
        var work = new DbQueueWork();
        var jobs = new JobStore(factory, participants: [new DbQueueParticipant(work)]);
        await Drain(Relay(work), now);
        await using (var db = factory.CreateDbContext()) await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxAttempts, 1));
        for (var i = 0; i < 2; i++) Assert.True(await jobs.CompleteAsync((await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default))!, now, "boom", default));
        await Drain(Relay(work), now); // m2 takes session s1; s2 is free.
        var dead = (await DeliveryJobs()).Where(x => x.State == JobState.DeadLetter).ToDictionary(x => JsonDocument.Parse(x.Payload).RootElement.GetProperty("messageId").GetString()!, x => x.Id);
        await using (var db = factory.CreateDbContext()) // The busy session's job is tried first.
            await db.Jobs.Where(x => x.Id == dead["m1"]).ExecuteUpdateAsync(s => s.SetProperty(x => x.FinishedUtc, now.AddMinutes(-1)));
        var result = (BulkResult)(await Admin().RequeueAllAsync("orders")).Body!;
        Assert.Equal(new BulkResult(1, 1), result);
        await using var check = factory.CreateDbContext();
        Assert.Equal(JobState.Pending, (await check.Jobs.SingleAsync(x => x.Id == dead["n1"])).State);
        Assert.Equal(JobState.DeadLetter, (await check.Jobs.SingleAsync(x => x.Id == dead["m1"])).State);
    }

    private sealed class CountingFactory(IDbContextFactory<RunnerDb> inner) : IDbContextFactory<RunnerDb>
    {
        public int Created;
        public RunnerDb CreateDbContext() { Interlocked.Increment(ref Created); return inner.CreateDbContext(); }
    }

    [Fact] public async Task Requeue_all_tries_a_busy_session_once_per_call()
    {
        await CreateQueue("orders", DbQueueKinds.Topic, session: true);
        await Subscribe("orders", "a");
        for (var i = 1; i <= 6; i++) await Publish("orders", $"m{i}", session: "s1");
        var work = new DbQueueWork();
        var jobs = new JobStore(factory, participants: [new DbQueueParticipant(work)]);
        for (var i = 0; i < 5; i++) // m1..m5 dead-letter one after another; m6 then holds the session.
        {
            await Drain(Relay(work), now);
            await using (var db = factory.CreateDbContext()) await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxAttempts, 1));
            Assert.True(await jobs.CompleteAsync((await jobs.ClaimAsync("w", now, TimeSpan.FromSeconds(30), default))!, now, "boom", default));
        }
        await Drain(Relay(work), now);
        var counting = new CountingFactory(factory);
        var admin = new DbQueueAdmin(counting, new DbQueueStore(factory, new DbQueueWork()));
        Assert.Equal(new BulkResult(0, 5), (BulkResult)(await admin.RequeueAllAsync("orders")).Body!);
        Assert.True(counting.Created <= 3, $"{counting.Created} database contexts for one busy session"); // not one transaction per job
    }

    [Fact] public async Task Package_subscriptions_wait_while_packages_are_disabled()
    {
        await CreateQueue("events", DbQueueKinds.Topic);
        await Subscribe("events", "plugin", packageId: "company.echo");
        await Subscribe("events", "job");
        await using (var db = factory.CreateDbContext())
        {
            db.PluginChannels.Add(new Runner.Engine.Packaging.PluginChannel { PackageId = "company.echo", ActiveVersion = "1.2.0", Enabled = true });
            await db.SaveChangesAsync();
        }
        await Publish("events", "m1");
        var relay = new DbQueueRelay(factory, new DbQueueWork(), [], packages: Microsoft.Extensions.Options.Options.Create(new Runner.Engine.Packaging.PackageOptions { Enabled = false }));
        await Drain(relay, now);
        Assert.Equal(["echo"], (await DeliveryJobs()).Select(x => x.Type));
        Assert.Single(await Messages("events")); // The package copy waits.
    }
}
