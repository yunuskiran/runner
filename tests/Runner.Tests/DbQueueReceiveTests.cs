using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private (DbQueueReceiver Receiver, DbQueueStore Queue, JobStore Jobs) ReceiveHarness()
    {
        var work = new DbQueueWork();
        return (new DbQueueReceiver(factory, work), new DbQueueStore(factory, work), new JobStore(factory, participants: [new DbQueueParticipant(work)]));
    }

    private async Task Publish(string queue, string id, DateTime? visible = null, DateTime? expires = null, string? session = null)
    {
        await using var db = factory.CreateDbContext();
        db.Add(new DbQueueMessage { QueueName = queue, MessageId = id, Body = $"\"{id}\"", State = DbQueueStates.Ready,
            EnqueuedUtc = now.AddSeconds(-1), VisibleUtc = visible ?? now.AddSeconds(-1), ExpiresUtc = expires, SessionId = session });
        await db.SaveChangesAsync();
    }

    private async Task<HostCall> Consumer(int attempts = 3, DateTime? at = null) { await Add(attempts); return new HostCall((await Claim(at))!); }

    private static Task<IReadOnlyList<ReceivedMessage>> Receive(DbQueueReceiver receiver, HostCall call, string queue, int max = 10) =>
        receiver.ReceiveAsync(call, queue, max, TimeSpan.Zero, null, default);

    [Fact] public async Task Receive_locks_in_sequence_order_and_hides_locked_messages()
    {
        var (receiver, _, _) = ReceiveHarness();
        await CreateQueue("work");
        foreach (var id in new[] { "m1", "m2", "m3" }) await Publish("work", id);
        var first = await Receive(receiver, await Consumer(), "work", 2);
        Assert.Equal(["m1", "m2"], first.Select(x => x.MessageId));
        Assert.All(first, x => Assert.Equal(1, x.DeliveryCount));
        var second = await Receive(receiver, await Consumer(), "work");
        Assert.Equal(["m3"], second.Select(x => x.MessageId));
    }

    [Fact] public async Task Complete_applies_only_when_consumer_job_succeeds()
    {
        var (receiver, _, jobs) = ReceiveHarness();
        await CreateQueue("work"); await Publish("work", "m1");
        var call = await Consumer();
        var message = Assert.Single(await Receive(receiver, call, "work"));
        await receiver.CompleteAsync(call, "work", message.LockToken, default);
        Assert.True(await jobs.CompleteAsync(call.Job, now, "boom", default)); // Consumer crashed after "complete".
        var back = Assert.Single(await Messages("work"));
        Assert.Equal((DbQueueStates.Ready, 1, (Guid?)null), (back.State, back.DeliveryCount, back.LockToken));
        var retry = new HostCall((await Claim(now.AddMinutes(10)))!);
        var again = Assert.Single(await Receive(receiver, retry, "work"));
        Assert.Equal(2, again.DeliveryCount);
        await receiver.CompleteAsync(retry, "work", again.LockToken, default);
        Assert.True(await jobs.CompleteAsync(retry.Job, now.AddMinutes(10), null, default));
        Assert.Empty(await Messages("work"));
    }

    [Fact] public async Task Deadletter_max_delivery_and_ttl_move_messages_to_deadletter_with_reason()
    {
        var (receiver, _, jobs) = ReceiveHarness();
        await using (var db = factory.CreateDbContext()) { db.Add(new DbQueueEntity { Name = "work", MaxDeliveryCount = 1 }); await db.SaveChangesAsync(); }
        await Publish("work", "expired", expires: now.AddSeconds(-1));
        await Publish("work", "poison");
        await Publish("work", "bad");
        var call = await Consumer();
        var received = await Receive(receiver, call, "work");
        Assert.Equal(["poison", "bad"], received.Select(x => x.MessageId));
        await receiver.AbandonAsync(call, "work", received[0].LockToken, default);
        await receiver.DeadLetterAsync(call, "work", received[1].LockToken, "bad_payload", default);
        Assert.Empty(await Receive(receiver, call, "work")); // "poison" exceeds MaxDeliveryCount on its second delivery.
        Assert.True(await jobs.CompleteAsync(call.Job, now, null, default));
        var letters = (await Messages("work")).ToDictionary(x => x.MessageId);
        Assert.Equal(3, letters.Count);
        Assert.All(letters.Values, x => Assert.Equal(DbQueueStates.DeadLetter, x.State));
        Assert.Equal(("expired", "max_delivery_exceeded", "bad_payload"),
            (letters["expired"].DeadLetterReason, letters["poison"].DeadLetterReason, letters["bad"].DeadLetterReason));
    }

    [Fact] public async Task Abandon_is_immediate_and_expired_lock_returns_message()
    {
        var (receiver, queue, _) = ReceiveHarness();
        await CreateQueue("work"); await Publish("work", "m1");
        var first = await Consumer();
        var message = Assert.Single(await Receive(receiver, first, "work"));
        await receiver.AbandonAsync(first, "work", message.LockToken, default);
        var second = await Consumer();
        Assert.Single(await Receive(receiver, second, "work"));
        await queue.MaintainAsync(DateTime.UtcNow.AddSeconds(61), default); // Lock (60 s) and the owner's lease expired.
        var back = Assert.Single(await Messages("work"));
        Assert.Equal((DbQueueStates.Ready, 2), (back.State, back.DeliveryCount));
    }

    [Fact] public async Task Second_consumer_cannot_settle_a_foreign_lock()
    {
        var (receiver, _, _) = ReceiveHarness();
        await CreateQueue("work"); await Publish("work", "m1");
        var owner = await Consumer();
        var message = Assert.Single(await Receive(receiver, owner, "work"));
        var stranger = await Consumer();
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => receiver.CompleteAsync(stranger, "work", message.LockToken, default));
        Assert.Equal("dbqueue_lock_lost", error.Code);
        await receiver.RenewLockAsync(owner, "work", message.LockToken, default);
    }

    [Fact] public async Task Receive_on_topic_fails_with_wrong_kind()
    {
        var (receiver, _, _) = ReceiveHarness();
        await CreateQueue("events", DbQueueKinds.Topic);
        var call = await Consumer();
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => Receive(receiver, call, "events"));
        Assert.Equal("dbqueue_wrong_kind", error.Code);
    }

    [Fact] public async Task Scheduled_message_is_invisible_until_its_visible_time()
    {
        var (receiver, _, _) = ReceiveHarness();
        await CreateQueue("work"); await Publish("work", "later", visible: DateTime.UtcNow.AddMinutes(5));
        Assert.Empty(await Receive(receiver, await Consumer(), "work"));
    }
}
