using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private (DbQueueSessions Sessions, DbQueueReceiver Receiver, JobStore Jobs) SessionHarness()
    {
        var work = new DbQueueWork();
        return (new DbQueueSessions(factory, work), new DbQueueReceiver(factory, work), new JobStore(factory, participants: [new DbQueueParticipant(work)]));
    }

    [Fact] public async Task Session_messages_are_delivered_in_send_order_to_one_consumer()
    {
        var (sessions, receiver, _) = SessionHarness();
        await CreateQueue("orders", session: true);
        await Publish("orders", "a", session: "s1"); await Publish("orders", "x", session: "s2"); await Publish("orders", "b", session: "s1");
        var first = await Consumer();
        var s1 = (await sessions.AcceptAsync(first, "orders", null, default))!;
        Assert.Equal("s1", s1.SessionId);
        Assert.Equal(["a", "b"], (await receiver.ReceiveAsync(first, "orders", 10, TimeSpan.Zero, s1.SessionLock, default)).Select(x => x.MessageId));
        var second = await Consumer();
        var s2 = (await sessions.AcceptAsync(second, "orders", null, default))!;
        Assert.Equal("s2", s2.SessionId);
        Assert.Equal(["x"], (await receiver.ReceiveAsync(second, "orders", 10, TimeSpan.Zero, s2.SessionLock, default)).Select(x => x.MessageId));
        Assert.Null(await sessions.AcceptAsync(await Consumer(), "orders", "s1", default));
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => receiver.ReceiveAsync(second, "orders", 10, TimeSpan.Zero, null, default));
        Assert.Equal("dbqueue_session_required", error.Code);
    }

    [Fact] public async Task Two_consumers_cannot_accept_the_same_session()
    {
        var (sessions, _, _) = SessionHarness();
        await CreateQueue("orders", session: true); await Publish("orders", "a", session: "s1");
        var consumers = new List<HostCall>();
        for (var i = 0; i < 8; i++) consumers.Add(await Consumer());
        var accepted = await Task.WhenAll(consumers.Select(c => sessions.AcceptAsync(c, "orders", "s1", default)));
        Assert.Single(accepted, x => x is not null);
    }

    [Fact] public async Task Session_state_persists_only_on_success()
    {
        var (sessions, _, jobs) = SessionHarness();
        await CreateQueue("orders", session: true); await Publish("orders", "a", session: "s1");
        var failing = await Consumer(attempts: 1);
        var lease = (await sessions.AcceptAsync(failing, "orders", "s1", default))!;
        await sessions.SetStateAsync(failing, "orders", lease.SessionLock, """{"step":1}""", default);
        Assert.Equal("""{"step":1}""", await sessions.GetStateAsync(failing, "orders", lease.SessionLock, default));
        Assert.True(await jobs.CompleteAsync(failing.Job, now, "boom", default));
        var next = await Consumer();
        var again = (await sessions.AcceptAsync(next, "orders", "s1", default))!; // The failed attempt released the session.
        Assert.Null(await sessions.GetStateAsync(next, "orders", again.SessionLock, default));
        await sessions.SetStateAsync(next, "orders", again.SessionLock, """{"step":2}""", default);
        Assert.True(await jobs.CompleteAsync(next.Job, now, null, default));
        var reader = await Consumer();
        var last = (await sessions.AcceptAsync(reader, "orders", "s1", default))!;
        Assert.Equal("""{"step":2}""", await sessions.GetStateAsync(reader, "orders", last.SessionLock, default));
    }

    [Fact] public async Task Expired_session_lock_can_be_taken_over()
    {
        var (sessions, _, _) = SessionHarness();
        await CreateQueue("orders", session: true); await Publish("orders", "a", session: "s1");
        var owner = await Consumer();
        Assert.NotNull(await sessions.AcceptAsync(owner, "orders", "s1", default));
        var other = await Consumer();
        Assert.Null(await sessions.AcceptAsync(other, "orders", "s1", default));
        await using (var db = factory.CreateDbContext()) // The owner's worker died: its job lease expired.
            await db.Jobs.Where(x => x.Id == owner.Job.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntilUtc, DateTime.UtcNow.AddSeconds(-1)));
        Assert.NotNull(await sessions.AcceptAsync(other, "orders", "s1", default));
    }

    [Fact] public async Task Session_takeover_returns_the_previous_owners_messages_in_order()
    {
        var (sessions, receiver, _) = SessionHarness();
        await CreateQueue("orders", session: true); await Publish("orders", "a", session: "s1"); await Publish("orders", "b", session: "s1");
        var owner = await Consumer();
        var held = (await sessions.AcceptAsync(owner, "orders", "s1", default))!;
        var a = Assert.Single(await receiver.ReceiveAsync(owner, "orders", 1, TimeSpan.Zero, held.SessionLock, default));
        await using (var db = factory.CreateDbContext()) // The owner stalls past its session lock; its message lock has not been swept yet.
            await db.Set<DbQueueSessionRow>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LockedUntilUtc, DateTime.UtcNow.AddSeconds(-1)));
        var other = await Consumer();
        var taken = (await sessions.AcceptAsync(other, "orders", "s1", default))!;
        Assert.Equal(["a", "b"], (await receiver.ReceiveAsync(other, "orders", 10, TimeSpan.Zero, taken.SessionLock, default)).Select(x => x.MessageId));
        var lost = await Assert.ThrowsAsync<JobExecutionException>(() => receiver.CompleteAsync(owner, "orders", a.LockToken, default));
        Assert.Equal("dbqueue_lock_lost", lost.Code);
    }

    private static bool IsDeadlock(Exception e) =>
        e is Microsoft.Data.SqlClient.SqlException { Number: 1205 } || e is Npgsql.PostgresException { SqlState: "40P01" } ||
        (e.InnerException is { } inner && IsDeadlock(inner)) || (e is AggregateException a && a.InnerExceptions.Any(IsDeadlock));

    [ServerFact] public async Task Relay_and_completion_run_concurrently_without_deadlocks()
    {
        await CreateQueue("events", DbQueueKinds.Topic, session: true);
        await Subscribe("events", "a");
        for (var i = 0; i < 200; i++) await Publish("events", $"m{i}", session: $"s{i % 20}");
        var work = new DbQueueWork();
        var jobs = new JobStore(factory, participants: [new DbQueueParticipant(work)]);
        var deadlocks = 0; var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var done = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        async Task Guarded(Func<Task> step)
        {
            while (!stop.IsCancellationRequested && Volatile.Read(ref done) < 200)
            {
                try { await step(); }
                catch (Exception e) when (IsDeadlock(e)) { Interlocked.Increment(ref deadlocks); }
                catch (Exception e) { errors.Add(e); return; }
            }
        }
        var relays = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Guarded(async () => { if (await Relay(work).FanOutAsync(now, default) + await Relay(work).DeliverAsync(now, default) == 0) await Task.Delay(5); })));
        var workers = Enumerable.Range(0, 8).Select(w => Task.Run(() => Guarded(async () =>
        {
            if (await jobs.ClaimAsync($"w{w}", now, TimeSpan.FromMinutes(5), default) is not { } job) { await Task.Delay(5); return; }
            Assert.True(await jobs.CompleteAsync(job, now, null, default));
            Interlocked.Increment(ref done);
        })));
        await Task.WhenAll(relays.Concat(workers));
        Assert.Empty(errors);
        Assert.Equal(0, deadlocks);
        var delivered = await DeliveryJobs();
        Assert.Equal(200, delivered.Count);
        Assert.Equal(200, delivered.Select(Delivery).Distinct().Count());
        Assert.All(delivered, x => Assert.Equal(JobState.Succeeded, x.State));
        Assert.Empty(await Messages("events"));
    }
}
