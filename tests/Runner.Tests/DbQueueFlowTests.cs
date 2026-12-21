using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.DbQueue;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private static string ParseError(string json) => Assert.Throws<FlowValidationException>(() => FlowParser.Parse(json)).Message;

    [Fact] public void Parser_validates_dbqueue_operations_and_limits()
    {
        FlowParser.Parse("""
            {"actions":[
              {"name":"s","type":"dbqueue","operation":"send","queue":"orders","body":"{{input}}","messageId":"o-{{input.id}}","properties":{"k":"{{input.id}}"},"delaySeconds":5},
              {"name":"r","type":"dbqueue","operation":"receive","queue":"orders","maxMessages":100,"maxWaitSeconds":20},
              {"name":"each","type":"foreach","items":"{{actions.r.messages}}","actions":[
                {"name":"d","type":"dbqueue","operation":"deadletter","queue":"orders","lockToken":"{{item.lockToken}}","reason":"bad"}]}
            ]}
            """);
        Assert.Contains("'queue' names a DbQueue", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"send","body":"x"}]}"""));
        Assert.Contains("'queue' names a DbQueue", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"send","queue":"{{input.q}}","body":"x"}]}"""));
        Assert.Contains("operation must be send, receive or deadletter", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"peek","queue":"q"}]}"""));
        Assert.Contains("'body' is required", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"send","queue":"q"}]}"""));
        Assert.Contains("'maxMessages' must be 1–100", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"receive","queue":"q","maxMessages":101}]}"""));
        Assert.Contains("'maxMessages' must be 1–100", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"receive","queue":"q","maxMessages":0}]}"""));
        Assert.Contains("'maxWaitSeconds' must be 0–20", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"receive","queue":"q","maxWaitSeconds":21}]}"""));
        Assert.Contains("'delaySeconds'", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"send","queue":"q","body":"x","delaySeconds":-1}]}"""));
        Assert.Contains("'lockToken' is required", ParseError("""{"actions":[{"name":"a","type":"dbqueue","operation":"deadletter","queue":"q"}]}"""));
    }

    private (FlowRunner Runner, HostOperationRegistry Host, JobStore Jobs) QueueFlowHarness(FakeApi? api = null, ClusterClock? clock = null)
    {
        var work = new DbQueueWork();
        var host = new HostOperationRegistry(DbQueueHostOperations.Create(new DbQueueStore(factory, work), new DbQueueReceiver(factory, work, clock), new DbQueueSessions(factory, work, clock)));
        var options = Options.Create(new FlowOptions { Http = { ["shop"] = new HttpConnection { BaseUrl = "https://shop.example.com/api/" } } });
        var runner = new FlowRunner(new FlowConnectors(api ?? new FakeApi(), options, new FakeMail()), new DatabaseCommands(Options.Create(new OperationOptions())));
        return (runner, host, new JobStore(factory, participants: [new DbQueueParticipant(work)]));
    }

    private async Task<bool> RunFlow(string json, JsonNode? input, string? failWith, DateTime? at = null, FakeApi? api = null)
    {
        var (runner, host, jobs) = QueueFlowHarness(api);
        var job = (await Claim(at))!;
        await runner.RunAsync(FlowParser.Parse(json), input, JobContexts.Create(job, jobs, host, _ => { }), default);
        return await jobs.CompleteAsync(job, at ?? now, failWith, default);
    }

    [Fact] public async Task Flow_sends_via_outbox_and_publishes_on_success_only()
    {
        await CreateQueue("orders");
        const string flow = """{"actions":[{"name":"s","type":"dbqueue","operation":"send","queue":"orders","body":"{{input}}","messageId":"o-{{input.id}}","properties":{"id":"{{input.id}}"}}]}""";
        await Add(attempts: 3);
        Assert.True(await RunFlow(flow, JsonNode.Parse("""{"id":7}"""), "boom"));
        Assert.Empty(await Messages("orders"));
        Assert.True(await RunFlow(flow, JsonNode.Parse("""{"id":7}"""), null, now.AddMinutes(10)));
        var message = Assert.Single(await Messages("orders"));
        Assert.Equal((DbQueueStates.Ready, "o-7", """{"id":7}""", """{"id":"7"}"""), (message.State, message.MessageId, message.Body, message.PropertiesJson));
    }

    private const string DrainFlow = """
        {"actions":[
          {"name":"r","type":"dbqueue","operation":"receive","queue":"work","maxMessages":10},
          {"name":"each","type":"foreach","items":"{{actions.r.messages}}","actions":[
            {"name":"bad","type":"condition","if":{"left":"{{item.body}}","op":"equals","right":"\"m2\""},
             "actions":[{"name":"dl","type":"dbqueue","operation":"deadletter","queue":"work","lockToken":"{{item.lockToken}}","reason":"rejected {{item.messageId}}"}]}
          ]}
        ]}
        """;

    [Fact] public async Task Flow_receive_foreach_completes_on_success_and_redelivers_on_failure()
    {
        await CreateQueue("work"); await Publish("work", "m1"); await Publish("work", "m3");
        await Add(attempts: 3);
        Assert.True(await RunFlow(DrainFlow, null, "boom"));
        Assert.All(await Messages("work"), m => Assert.Equal((DbQueueStates.Ready, 1), (m.State, m.DeliveryCount)));
        Assert.True(await RunFlow(DrainFlow, null, null, now.AddMinutes(10)));
        Assert.Empty(await Messages("work"));
    }

    [Fact] public async Task Flow_deadletter_inside_foreach_moves_selected_message()
    {
        await CreateQueue("work"); await Publish("work", "m1"); await Publish("work", "m2");
        await Add();
        Assert.True(await RunFlow(DrainFlow, null, null));
        var left = Assert.Single(await Messages("work"));
        Assert.Equal(("m2", DbQueueStates.DeadLetter, "rejected m2"), (left.MessageId, left.State, left.DeadLetterReason));
    }

    [Fact] public void Flow_validator_rejects_dbqueue_when_module_disabled()
    {
        var actions = FlowParser.Parse("""{"actions":[{"name":"s","type":"dbqueue","operation":"send","queue":"orders","body":"x"}]}""").Actions;
        var connectors = new FlowConnectors(new FakeApi(), Options.Create(new FlowOptions()), new FakeMail());
        Assert.Equal("DbQueue module is not enabled", Assert.Single(FlowPayloadValidator.MissingResources(actions, connectors, new OperationOptions(), new HostOperationRegistry([]))));
        var (_, host, _) = QueueFlowHarness();
        Assert.Empty(FlowPayloadValidator.MissingResources(actions, connectors, new OperationOptions(), host));
    }

    [Fact] public async Task Flow_retry_does_not_replay_checkpoints_for_newly_received_messages()
    {
        // A retried attempt may receive different messages; per-item checkpoints of the failed attempt must not be replayed for them.
        var api = new FakeApi();
        var (runner, host, jobs) = QueueFlowHarness(api);
        await CreateQueue("work"); await Publish("work", "1");
        var saved = new Dictionary<string, string>();
        var flow = FlowParser.Parse("""
            {"actions":[
              {"name":"r","type":"dbqueue","operation":"receive","queue":"work"},
              {"name":"each","type":"foreach","items":"{{actions.r.messages}}","actions":[
                {"name":"detail","type":"http","connection":"shop","path":"/orders/{{item.messageId}}"}]}
            ]}
            """);
        JobContext Context(Job job) => JobContexts.Create(job, jobs, host, _ => { }) with
        {
            LoadCheckpointsAsync = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(saved)),
            SaveCheckpointAsync = (key, value, _) => { lock (saved) saved.TryAdd(key, value); return Task.CompletedTask; }
        };
        await Add(attempts: 3);
        var first = (await Claim())!;
        await runner.RunAsync(flow, null, Context(first), default);
        Assert.True(await jobs.CompleteAsync(first, now, "boom", default));
        // Another consumer took message 1 meanwhile; message 2 arrives.
        await using (var db = factory.CreateDbContext()) { db.RemoveRange(db.Set<DbQueueMessage>()); await db.SaveChangesAsync(); }
        await Publish("work", "2");
        var retry = (await Claim(now.AddMinutes(10)))!;
        await runner.RunAsync(flow, null, Context(retry), default);
        Assert.True(await jobs.CompleteAsync(retry, now.AddMinutes(10), null, default));
        Assert.Equal(["/api/orders/1", "/api/orders/2"], api.Paths);
        Assert.Empty(await Messages("work"));
    }

    [Fact] public async Task Flow_receive_completes_when_processing_outlasts_the_message_lock()
    {
        await CreateQueue("work"); await Publish("work", "m1");
        await Add(attempts: 3);
        var api = new FakeApi
        {
            OnCall = async () => // A slow step: the message lock (LockSeconds) lapses before the flow finishes.
            {
                await using var db = factory.CreateDbContext();
                await db.Set<DbQueueMessage>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LockedUntilUtc, DateTime.UtcNow.AddSeconds(-1)));
            }
        };
        const string flow = """
            {"actions":[
              {"name":"r","type":"dbqueue","operation":"receive","queue":"work"},
              {"name":"list","type":"http","connection":"shop","path":"/orders"}
            ]}
            """;
        Assert.True(await RunFlow(flow, null, null, api: api));
        Assert.Empty(await Messages("work"));
    }

    [Fact] public async Task Flow_session_receive_waits_for_a_session_to_become_available()
    {
        await CreateQueue("orders", session: true);
        await Publish("orders", "late", visible: DateTime.UtcNow.AddMilliseconds(800), session: "s1");
        await Add(attempts: 3);
        const string flow = """
            {"actions":[{"name":"r","type":"dbqueue","operation":"receive","queue":"orders","maxWaitSeconds":5}]}
            """;
        Assert.True(await RunFlow(flow, null, null));
        Assert.Empty(await Messages("orders")); // Received within the wait, then completed by the successful run.
    }

    private async Task SetLockSeconds(string queue, int seconds)
    {
        await using var db = factory.CreateDbContext();
        await db.Set<DbQueueEntity>().Where(x => x.Name == queue).ExecuteUpdateAsync(s => s.SetProperty(x => x.LockSeconds, seconds));
    }

    private const string ReceiveThenCall = """
        {"actions":[
          {"name":"r","type":"dbqueue","operation":"receive","queue":"work"},
          {"name":"list","type":"http","connection":"shop","path":"/orders"}
        ]}
        """;

    [Fact] public async Task Flow_run_longer_than_the_lock_keeps_its_messages()
    {
        await CreateQueue("work"); await SetLockSeconds("work", 5); await Publish("work", "m1");
        await Add(attempts: 3);
        var api = new FakeApi
        {
            OnCall = async () => // A slow step that outlasts the 5 s lock twice over; maintenance must not release the message.
            {
                await Task.Delay(TimeSpan.FromSeconds(12));
                await new DbQueueStore(factory, new DbQueueWork()).MaintainAsync(DateTime.UtcNow, default);
                var held = Assert.Single(await Messages("work"));
                Assert.Equal((DbQueueStates.Locked, 1), (held.State, held.DeliveryCount));
                Assert.True(held.LockedUntilUtc > DateTime.UtcNow);
            }
        };
        Assert.True(await RunFlow(ReceiveThenCall, null, null, api: api));
        Assert.Empty(await Messages("work")); // Completed once by the successful run.
    }

    private sealed class SkewedTime(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }

    [Fact] public async Task Flow_lock_renewal_follows_the_queue_lock_when_the_server_clock_is_ahead()
    {
        await CreateQueue("work"); await SetLockSeconds("work", 5); await Publish("work", "m1");
        await Add(attempts: 3);
        var server = new ClusterClock(factory, new SkewedTime(TimeSpan.FromMinutes(10))); // The database clock runs 10 minutes ahead of this host.
        var at = server.UtcNow;
        var (runner, host, jobs) = QueueFlowHarness(new FakeApi
        {
            OnCall = async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(12));
                var held = Assert.Single(await Messages("work"));
                Assert.Equal((DbQueueStates.Locked, 1), (held.State, held.DeliveryCount));
                Assert.True(held.LockedUntilUtc > server.UtcNow, "the lock lapsed: renewal waited for the local clock");
            }
        }, server);
        var job = (await store.ClaimAsync("test-worker", at, TimeSpan.FromMinutes(5), default))!;
        await runner.RunAsync(FlowParser.Parse(ReceiveThenCall), null, JobContexts.Create(job, jobs, host, _ => { }), default);
        Assert.True(await jobs.CompleteAsync(job, at, null, default));
        Assert.Empty(await Messages("work"));
    }

    [Fact] public async Task Flow_lock_renewal_stops_after_lock_lost()
    {
        await CreateQueue("work"); await SetLockSeconds("work", 5); await Publish("work", "m1");
        await Add(attempts: 3);
        var (runner, host, jobs) = QueueFlowHarness(new FakeApi
        {
            OnCall = async () =>
            {
                // Another owner takes the lock: the next renewal answers dbqueue_lock_lost and renewal stops.
                await using (var db = factory.CreateDbContext())
                    await db.Set<DbQueueMessage>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LockOwnerLeaseToken, Guid.NewGuid()));
                await Task.Delay(TimeSpan.FromSeconds(8));
            }
        });
        var job = (await Claim())!;
        var context = JobContexts.Create(job, jobs, host, _ => { });
        var renewals = 0; var lost = 0;
        var invoke = context.InvokeHostAsync!;
        context = context with
        {
            InvokeHostAsync = async (operation, request, ct) =>
            {
                if (operation != "dbqueue.renewLock") return await invoke(operation, request, ct);
                Interlocked.Increment(ref renewals);
                try { return await invoke(operation, request, ct); }
                catch (RunnerOperationException e) when (e.Code == "dbqueue_lock_lost") { Interlocked.Increment(ref lost); throw; }
            }
        };
        await runner.RunAsync(FlowParser.Parse(ReceiveThenCall), null, context, default);
        Assert.Equal((1, 1), (renewals, lost)); // One renewal at LockSeconds/2 found the lock lost; no further attempts.
        Assert.True(await jobs.CompleteAsync(job, now, null, default));
        Assert.Single(await Messages("work")); // The stale lock is not settled by this run.
    }

    [Fact] public async Task Flow_keeps_an_empty_session_locked_for_the_whole_run()
    {
        await CreateQueue("orders", session: true); await SetLockSeconds("orders", 5);
        await Add(attempts: 3);
        var api = new FakeApi
        {
            OnCall = async () => // No messages yet, but the run owns session s1 until it ends.
            {
                await Task.Delay(TimeSpan.FromSeconds(12));
                await using var db = factory.CreateDbContext();
                var row = await db.Set<DbQueueSessionRow>().SingleAsync(x => x.SessionId == "s1");
                Assert.True(row.LockedUntilUtc > DateTime.UtcNow, "the session lock lapsed while the run still owned it");
            }
        };
        const string flow = """
            {"actions":[
              {"name":"r","type":"dbqueue","operation":"receive","queue":"orders","sessionId":"s1"},
              {"name":"list","type":"http","connection":"shop","path":"/orders"}
            ]}
            """;
        Assert.True(await RunFlow(flow, null, null, api: api));
    }

    [Fact] public async Task Flow_session_lock_renewal_stops_after_session_lock_lost()
    {
        await CreateQueue("orders", session: true); await SetLockSeconds("orders", 5); await Publish("orders", "m1", session: "s1");
        await Add(attempts: 3);
        var (runner, host, jobs) = QueueFlowHarness(new FakeApi
        {
            OnCall = async () =>
            {
                // Another owner takes the session: the next session renewal answers dbqueue_session_lock_lost and renewal stops.
                await using (var db = factory.CreateDbContext())
                    await db.Set<DbQueueSessionRow>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LockOwnerLeaseToken, Guid.NewGuid()));
                await Task.Delay(TimeSpan.FromSeconds(8));
            }
        });
        var job = (await Claim())!;
        var context = JobContexts.Create(job, jobs, host, _ => { });
        int sessionRenewals = 0, messageRenewals = 0;
        var invoke = context.InvokeHostAsync!;
        context = context with
        {
            WriteLogAsync = (_, _, _) => throw new InvalidOperationException("log sink full"), // a failing log never fails the run
            InvokeHostAsync = (operation, request, ct) =>
            {
                if (operation == "dbqueue.renewSessionLock") Interlocked.Increment(ref sessionRenewals);
                if (operation == "dbqueue.renewLock") Interlocked.Increment(ref messageRenewals);
                return invoke(operation, request, ct);
            }
        };
        await runner.RunAsync(FlowParser.Parse(ReceiveThenCall.Replace("\"work\"", "\"orders\"")), null, context, default);
        Assert.Equal((1, 0), (sessionRenewals, messageRenewals));
    }
}
