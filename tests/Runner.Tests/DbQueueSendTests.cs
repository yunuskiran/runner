using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private (DbQueueStore Queue, JobStore Jobs) QueueHarness()
    {
        var work = new DbQueueWork();
        var queue = new DbQueueStore(factory, work);
        return (queue, new JobStore(factory, participants: [new DbQueueParticipant(work)]));
    }

    private async Task CreateQueue(string name, string kind = DbQueueKinds.Queue, bool session = false, bool enabled = true)
    {
        await using var db = factory.CreateDbContext();
        db.Add(new DbQueueEntity { Name = name, Kind = kind, RequiresSession = session, Enabled = enabled });
        await db.SaveChangesAsync();
    }

    private async Task<List<DbQueueMessage>> Messages(string queue)
    {
        await using var db = factory.CreateDbContext();
        return await db.Set<DbQueueMessage>().AsNoTracking().Where(x => x.QueueName == queue).OrderBy(x => x.SequenceNumber).ToListAsync();
    }

    private static SendRequest Send(string queue, string? id = null, string body = """{"n":1}""", string? session = null) =>
        new(queue, body, id, null, session, null, null, null);

    [Fact] public async Task Sent_message_is_published_only_when_job_succeeds()
    {
        var (queue, jobs) = QueueHarness();
        await CreateQueue("orders");
        await Add(); var job = (await Claim())!;
        var id = await queue.SendAsync(new HostCall(job), Send("orders", "m1"), default);
        Assert.Equal("m1", id);
        Assert.Equal(DbQueueStates.Staged, Assert.Single(await Messages("orders")).State);
        Assert.True(await jobs.CompleteAsync(job, now, null, default));
        var published = Assert.Single(await Messages("orders"));
        Assert.Equal((DbQueueStates.Ready, "m1", """{"n":1}"""), (published.State, published.MessageId, published.Body));
        Assert.Equal(now, published.VisibleUtc);
    }

    [Fact] public async Task Failed_attempt_drops_staged_messages_and_retry_does_not_duplicate()
    {
        var (queue, jobs) = QueueHarness();
        await CreateQueue("orders");
        await Add(attempts: 3);
        var first = (await Claim())!;
        await queue.SendAsync(new HostCall(first), Send("orders", "m1"), default);
        await queue.SendAsync(new HostCall(first), Send("orders", "m1"), default);
        Assert.Single(await Messages("orders"));
        Assert.True(await jobs.CompleteAsync(first, now, "boom", default));
        Assert.Empty(await Messages("orders"));
        var retry = (await Claim(now.AddMinutes(10)))!;
        await queue.SendAsync(new HostCall(retry), Send("orders", "m1"), default);
        Assert.True(await jobs.CompleteAsync(retry, now.AddMinutes(10), null, default));
        Assert.Equal(DbQueueStates.Ready, Assert.Single(await Messages("orders")).State);
    }

    [Fact] public async Task Expired_lease_staged_messages_are_never_published()
    {
        var (queue, jobs) = QueueHarness();
        await CreateQueue("orders");
        await Add(); var job = (await Claim())!;
        await queue.SendAsync(new HostCall(job), Send("orders"), default);
        Assert.False(await jobs.CompleteAsync(job, now.AddSeconds(31), null, default));
        await queue.MaintainAsync(now.AddSeconds(61), default); // Past the lease and the clock-skew grace.
        Assert.Empty(await Messages("orders"));
    }

    [Fact] public async Task Duplicate_message_id_inside_window_is_dropped_after_delete()
    {
        var (queue, jobs) = QueueHarness();
        await CreateQueue("orders");
        await Add(); var first = (await Claim())!;
        await queue.SendAsync(new HostCall(first), Send("orders", "dup"), default);
        Assert.True(await jobs.CompleteAsync(first, now, null, default));
        await using (var db = factory.CreateDbContext()) await db.Set<DbQueueMessage>().ExecuteDeleteAsync(); // Consumed and gone.
        await Add(); var second = (await Claim())!;
        await queue.SendAsync(new HostCall(second), Send("orders", "dup"), default);
        Assert.True(await jobs.CompleteAsync(second, now, null, default));
        Assert.Empty(await Messages("orders")); // Still inside the 600 s window.
        var later = now.AddSeconds(700);
        await Add(); var third = (await Claim(later))!;
        await queue.SendAsync(new HostCall(third), Send("orders", "dup"), default);
        Assert.True(await jobs.CompleteAsync(third, later, null, default));
        Assert.Single(await Messages("orders"));
    }

    [Fact] public async Task Send_rejects_unknown_disabled_sessionless_and_oversize()
    {
        var (queue, _) = QueueHarness();
        await CreateQueue("off", enabled: false); await CreateQueue("sessions", session: true); await CreateQueue("orders");
        await Add(); var call = new HostCall((await Claim())!);
        async Task<string> Code(SendRequest request) => (await Assert.ThrowsAsync<JobExecutionException>(() => queue.SendAsync(call, request, default))).Code;
        Assert.Equal("dbqueue_unknown_queue", await Code(Send("missing")));
        Assert.Equal("dbqueue_queue_disabled", await Code(Send("off")));
        Assert.Equal("dbqueue_session_required", await Code(Send("sessions")));
        Assert.Equal("dbqueue_body_too_large", await Code(Send("orders", body: new string('x', 256 * 1024 + 1))));
        Assert.Equal("dbqueue_invalid_request", await Code(Send("orders", id: new string('m', 129))));
        await using var db = factory.CreateDbContext();
        Assert.Equal(0, await db.Set<DbQueueMessage>().CountAsync());
    }

    [Fact] public async Task Stale_lease_cannot_send()
    {
        var (queue, _) = QueueHarness();
        await CreateQueue("orders");
        await Add(); var job = (await Claim())!;
        await using (var db = factory.CreateDbContext())
            await db.Jobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntilUtc, DateTime.UtcNow.AddSeconds(-1)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.SendAsync(new HostCall(job), Send("orders"), default));
        Assert.Empty(await Messages("orders"));
    }

    [ServerFact] public async Task Concurrent_publishes_of_one_message_id_both_complete()
    {
        var (queue, jobs) = QueueHarness();
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new DbQueueEntity { Name = "orders", Kind = DbQueueKinds.Queue, Enabled = true, DuplicateWindowSeconds = 600 });
            await db.SaveChangesAsync();
        }
        for (var round = 0; round < 5; round++)
        {
            var producers = new List<Job>();
            for (var i = 0; i < 4; i++) { await Add(); var job = (await Claim())!; await queue.SendAsync(new HostCall(job), Send("orders", $"dup-{round}"), default); producers.Add(job); }
            var completed = await Task.WhenAll(producers.Select(job => Task.Run(() => jobs.CompleteAsync(job, now, null, default))));
            Assert.All(completed, Assert.True);
        }
        Assert.Equal(5, (await Messages("orders")).Count(x => x.State == DbQueueStates.Ready));
    }

    [Fact] public async Task Maintenance_forgets_leases_of_attempts_that_ended_without_completion()
    {
        var work = new DbQueueWork();
        var queue = new DbQueueStore(factory, work);
        await CreateQueue("orders");
        await Add(); var job = (await Claim())!;
        await queue.SendAsync(new HostCall(job), Send("orders"), default);
        Assert.True(work.Has(job.LeaseToken));
        await queue.MaintainAsync(now.AddMinutes(5), default); // The attempt's lease ran out; it never completed here.
        Assert.False(work.Has(job.LeaseToken));
    }

    [Fact] public async Task Staged_sends_survive_maintenance_just_after_lease_expiry()
    {
        var (queue, _) = QueueHarness();
        await CreateQueue("orders");
        await Add(); var job = (await Claim())!;
        await queue.SendAsync(new HostCall(job), Send("orders"), default);
        await queue.MaintainAsync(now.AddSeconds(31), default); // 1 s past the lease: a completing worker's clock may lag.
        Assert.Equal(DbQueueStates.Staged, Assert.Single(await Messages("orders")).State);
    }
}
