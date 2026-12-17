using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.DbQueue;
using Runner.DbQueue.Abstractions;
using Runner.Engine;
using Xunit;
using QueueMessage = Runner.DbQueue.DbQueueMessage;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private (HostOperationRegistry Host, JobStore Jobs) ClientHarness()
    {
        var work = new DbQueueWork();
        var host = new HostOperationRegistry(DbQueueHostOperations.Create(new DbQueueStore(factory, work), new DbQueueReceiver(factory, work), new DbQueueSessions(factory, work)));
        return (host, new JobStore(factory, participants: [new DbQueueParticipant(work)]));
    }

    [Fact] public async Task Client_send_receive_complete_round_trip_in_process()
    {
        var (host, jobs) = ClientHarness();
        await CreateQueue("orders");
        await Add(); var producer = (await Claim())!;
        var queue = JobContexts.Create(producer, jobs, host, _ => { }).GetDbQueue();
        var id = await queue.SendAsync("orders", """{"order":42}""", new DbQueueSendOptions(MessageId: "o-42", Properties: new Dictionary<string, string> { ["kind"] = "new" }));
        Assert.Equal("o-42", id);
        Assert.True(await jobs.CompleteAsync(producer, now, null, default));
        await Add(); var consumer = (await Claim())!;
        var client = JobContexts.Create(consumer, jobs, host, _ => { }).GetDbQueue();
        var message = Assert.Single(await client.ReceiveAsync("orders", 10));
        Assert.Equal(("o-42", """{"order":42}""", "new", 1), (message.MessageId, message.Body, message.Properties["kind"], message.DeliveryCount));
        await client.CompleteAsync(message);
        Assert.True(await jobs.CompleteAsync(consumer, now, null, default));
        await using var db = factory.CreateDbContext();
        Assert.Equal(0, await db.Set<QueueMessage>().CountAsync());
    }

    [Fact] public async Task Client_sessions_keep_state_through_the_abstraction()
    {
        var (host, jobs) = ClientHarness();
        await CreateQueue("orders", session: true);
        await Add(); var producer = (await Claim())!;
        var queue = JobContexts.Create(producer, jobs, host, _ => { }).GetDbQueue();
        await queue.SendAsync("orders", "a", new DbQueueSendOptions(SessionId: "s1"));
        Assert.True(await jobs.CompleteAsync(producer, now, null, default));
        await Add(); var consumer = (await Claim())!;
        var session = (await JobContexts.Create(consumer, jobs, host, _ => { }).GetDbQueue().AcceptSessionAsync("orders"))!;
        Assert.Equal("s1", session.SessionId);
        Assert.Equal("a", Assert.Single(await session.ReceiveAsync(5)).Body);
        await session.SetStateAsync("""{"seen":1}""");
        Assert.Equal("""{"seen":1}""", await session.GetStateAsync());
    }

    [Fact] public async Task Client_errors_surface_with_stable_codes()
    {
        var (host, jobs) = ClientHarness();
        await Add(); var job = (await Claim())!;
        var queue = JobContexts.Create(job, jobs, host, _ => { }).GetDbQueue();
        var error = await Assert.ThrowsAnyAsync<RunnerOperationException>(() => queue.SendAsync("missing", "x"));
        Assert.Equal("dbqueue_unknown_queue", error.Code);
    }

    [Fact] public void Client_without_module_throws_clear_error()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new JobContext(Guid.NewGuid(), "{}", 1).GetDbQueue());
        Assert.Contains("dbqueue module", error.Message);
    }

    [Fact] public async Task Client_round_trip_in_process_mode_child()
    {
        var (host, jobs) = ClientHarness();
        await CreateQueue("orders");
        var hostDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Runner.Host/bin/Release/net11.0/Runner.Host.dll"));
        var executor = new IsolatedExecutor(Options.Create(new ExecutionOptions { ExecutorAssembly = hostDll }), Options.Create(new OperationOptions()));
        await Add(); var job = (await Claim())!;
        string? result = null;
        var context = JobContexts.Create(job, jobs, host, json => result = json) with { Payload = """{"dbqueueSend":{"queue":"orders","body":"from-child"}}""" };
        await executor.ExecuteAsync(context, Path.Combine(AppContext.BaseDirectory, "package-fixture"),
            new Runner.Engine.Packaging.PackageInfo("echo", "1.0.0", "Runner.SamplePlugin.dll", "Runner.SamplePlugin.EchoPlugin", "", DateTime.UtcNow), null, default);
        Assert.Contains("messageId", result);
        Assert.True(await jobs.CompleteAsync(job, now, null, default));
        Assert.Equal("from-child", Assert.Single(await Messages("orders")).Body);
    }

    [Fact] public async Task Receive_returns_only_what_fits_one_host_response()
    {
        var (host, jobs) = ClientHarness();
        await CreateQueue("big");
        await using (var db = factory.CreateDbContext())
        {
            for (var i = 0; i < 10; i++) // 200 KB each; '<' is escaped by the default JSON encoder.
                db.Add(new QueueMessage { QueueName = "big", MessageId = $"b{i}", Body = new string('<', 200_000), State = DbQueueStates.Ready,
                    EnqueuedUtc = now.AddSeconds(-1), VisibleUtc = now.AddSeconds(-1) });
            await db.SaveChangesAsync();
        }
        await Add(); var consumer = (await Claim())!;
        var client = JobContexts.Create(consumer, jobs, host, _ => { }).GetDbQueue();
        var received = await client.ReceiveAsync("big", 10);
        Assert.InRange(received.Count, 1, 9);
        Assert.All(received, m => Assert.Equal(200_000, m.Body.Length));
        await using var check = factory.CreateDbContext();
        Assert.All(await check.Set<QueueMessage>().Where(x => x.State == DbQueueStates.Ready).ToListAsync(), m => Assert.Equal(0, m.DeliveryCount));
    }
}
