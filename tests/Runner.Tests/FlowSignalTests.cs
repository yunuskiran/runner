using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

/// <summary>Durable waits: a signal is stored, wakes the suspended run and becomes the step output.</summary>
public sealed partial class StoreTests
{
    private const string WaitFlow = """
        {"actions":[{"name":"approval","type":"wait","signal":"approve","timeoutSeconds":3600},
                    {"name":"check","type":"condition","if":{"left":"{{actions.approval.payload.ok}}","op":"equals","right":true},
                     "else":[{"name":"no","type":"fail","code":"rejected"}]}]}
        """;

    private JobStore FlowStore() => new(factory, participants: [new FlowRunParticipant()]);
    private FlowRunStore RunStore() => new(factory, Launcher());

    private async Task<Guid> StartFlow(string definition, string name = "waiter", int attempts = 3)
    {
        await using var db = factory.CreateDbContext();
        db.Set<FlowRecord>().Add(new FlowRecord { Name = name, Version = 1, DefinitionJson = definition });
        await db.SaveChangesAsync();
        var job = (await Launcher().EnqueueAsync(db, name, 1, null, null, null, now, default)).Job!;
        if (attempts != 3) await db.Jobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxAttempts, attempts));
        return job.Id;
    }

    /// <summary>One worker turn: claims the next job at <paramref name="at"/>, runs it and completes, fails or suspends it.</summary>
    private async Task<(Job Job, string Outcome)?> Turn(DateTime at, Func<Task>? beforeSuspend = null)
    {
        var jobs = FlowStore();
        if (await jobs.ClaimAsync("w", at, TimeSpan.FromSeconds(30), default) is not { } job) return null;
        var options = Options.Create(new FlowOptions());
        var runner = new FlowRunner(new FlowConnectors(new FakeApi(), options, new FakeMail()), new DatabaseCommands(Options.Create(new OperationOptions())), null, RunStore()) { Clock = () => at };
        string? result = null;
        var context = new JobContext(job.Id, job.Payload, job.Attempts)
        {
            LoadCheckpointsAsync = ct => jobs.LoadCheckpointsAsync(job.Id, ct),
            SaveCheckpointAsync = (key, value, ct) => jobs.SaveCheckpointAsync(job, key, value, ct),
            ReportResult = x => result = x
        };
        try { await new FlowJobHandler(factory, runner).ExecuteAsync(context, default); }
        catch (JobSuspendedException e)
        {
            if (beforeSuspend is not null) await beforeSuspend();
            Assert.True(await jobs.SuspendAsync(job, at, e.ResumeAtUtc, e.Step, default)); return (job, "suspended");
        }
        catch (JobExecutionException e) { Assert.True(await jobs.CompleteAsync(job, at, e.Code, default)); return (job, e.Code); }
        Assert.True(await jobs.CompleteAsync(job, at, null, default, result)); return (job, "succeeded");
    }

    private async Task<Job> Row(Guid id) { await using var db = factory.CreateDbContext(); return await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == id); }
    private async Task<JsonNode?> StepOutput(Guid id, string path) =>
        JsonNode.Parse((await store.LoadCheckpointsAsync(id, default))[path])!["output"];

    [Fact] public async Task Wait_suspends_until_timeout_and_signal_wakes_it()
    {
        var id = await StartFlow(WaitFlow);
        Assert.Equal("suspended", (await Turn(now))!.Value.Outcome);
        Assert.Equal((JobState.Pending, 0, now.AddHours(1)), ((await Row(id)).State, (await Row(id)).Attempts, (await Row(id)).AvailableUtc));
        Assert.Equal(["approve"], (await RunStore().WaitsAsync(id, default))!.Select(x => x.Signal));
        Assert.Null(await Turn(now.AddMinutes(1)));
        Assert.Equal(201, (await RunStore().SignalAsync(id, "approve", JsonNode.Parse("""{"ok":true}"""), "ann", now.AddMinutes(1), default)).Status);
        Assert.Equal("succeeded", (await Turn(now.AddMinutes(1)))!.Value.Outcome);
        var output = (await StepOutput(id, "approval"))!;
        Assert.Equal(("approve", true, "ann"), (output["signal"]!.GetValue<string>(), output["payload"]!["ok"]!.GetValue<bool>(), output["by"]!.GetValue<string>()));
        Assert.Empty((await RunStore().WaitsAsync(id, default))!);
    }

    [Fact] public async Task Signal_before_wait_is_consumed()
    {
        var id = await StartFlow(WaitFlow);
        Assert.Equal(201, (await RunStore().SignalAsync(id, "approve", JsonNode.Parse("""{"ok":true}"""), "ann", now, default)).Status);
        Assert.Equal("succeeded", (await Turn(now))!.Value.Outcome);
    }

    [Fact] public async Task Signal_racing_with_the_suspend_is_not_lost()
    {
        var id = await StartFlow(WaitFlow);
        // The run saw no signal; the signal commits before the suspend does. The job must be claimable at once.
        var turn = await Turn(now, async () => Assert.Equal(201, (await RunStore().SignalAsync(id, "approve", JsonNode.Parse("""{"ok":true}"""), "ann", now, default)).Status));
        Assert.Equal("suspended", turn!.Value.Outcome);
        Assert.Equal("succeeded", (await Turn(now))!.Value.Outcome);
    }

    [Fact] public async Task Early_signal_for_a_later_wait_does_not_spin_a_delay()
    {
        var id = await StartFlow("""{"actions":[{"name":"pause","type":"delay","seconds":600},{"name":"approval","type":"wait","signal":"approve","timeoutSeconds":60}]}""");
        await RunStore().SignalAsync(id, "approve", null, "ann", now, default);
        Assert.Equal("suspended", (await Turn(now))!.Value.Outcome);
        Assert.Equal(now.AddSeconds(600), (await Row(id)).AvailableUtc);
        Assert.Equal("succeeded", (await Turn(now.AddSeconds(600)))!.Value.Outcome);
    }

    [Fact] public async Task Wait_timeout_fails_by_default()
    {
        var id = await StartFlow(WaitFlow, attempts: 1);
        await Turn(now);
        Assert.Equal("flow_wait_timeout", (await Turn(now.AddHours(1)))!.Value.Outcome);
        Assert.Equal(JobState.DeadLetter, (await Row(id)).State);
    }

    [Fact] public async Task Wait_timeout_can_continue_and_a_late_signal_does_not_change_the_replay()
    {
        var id = await StartFlow("""
            {"actions":[{"name":"approval","type":"wait","signal":"approve","timeoutSeconds":60,"onTimeout":"continue"},
                        {"name":"pause","type":"delay","seconds":60},
                        {"name":"check","type":"condition","if":{"left":"{{actions.approval.timedOut}}","op":"equals","right":true},"else":[{"name":"no","type":"fail","code":"changed"}]}]}
            """);
        await Turn(now);
        Assert.Equal("suspended", (await Turn(now.AddSeconds(60)))!.Value.Outcome); // timed out, now in the delay
        Assert.True((await StepOutput(id, "approval"))!["timedOut"]!.GetValue<bool>());
        Assert.Equal(409, (await RunStore().SignalAsync(id, "approve", null, "ann", now.AddSeconds(61), default)).Status); // the wait is over
        await using (var db = factory.CreateDbContext()) { db.Add(new FlowSignal { JobId = id, Name = "approve", CreatedUtc = now }); await db.SaveChangesAsync(); }
        Assert.Equal("succeeded", (await Turn(now.AddSeconds(121)))!.Value.Outcome);
    }

    [Fact] public async Task A_wait_that_timed_out_in_a_try_is_closed_and_cannot_spin_the_escalation()
    {
        var id = await StartFlow("""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"first","type":"wait","signal":"first","timeoutSeconds":60}],
              "catch":[{"name":"second","type":"wait","signal":"second","timeoutSeconds":3600}]}]}
            """);
        await Turn(now);
        Assert.Equal("suspended", (await Turn(now.AddSeconds(60)))!.Value.Outcome);
        Assert.Equal(["second"], (await RunStore().WaitsAsync(id, default))!.Select(x => x.Signal));
        Assert.Equal(409, (await RunStore().SignalAsync(id, "first", null, "ann", now.AddSeconds(61), default)).Status);
        // Even a signal that is already stored for the closed wait must not resume the run at once, again and again.
        await using (var db = factory.CreateDbContext()) { db.Add(new FlowSignal { JobId = id, Name = "first", CreatedUtc = now }); await db.SaveChangesAsync(); await JobStore.WakeAsync(db, id, now.AddSeconds(62), default); }
        Assert.Equal("suspended", (await Turn(now.AddSeconds(62)))!.Value.Outcome);
        Assert.Equal(now.AddSeconds(3660), (await Row(id)).AvailableUtc);
        Assert.Equal(201, (await RunStore().SignalAsync(id, "second", null, "ann", now.AddSeconds(63), default)).Status);
        Assert.Equal("succeeded", (await Turn(now.AddSeconds(63)))!.Value.Outcome);
    }

    [Fact] public async Task Signal_first_write_wins()
    {
        var id = await StartFlow(WaitFlow);
        await Turn(now);
        Assert.Equal(201, (await RunStore().SignalAsync(id, "approve", JsonNode.Parse("""{"ok":true}"""), "ann", now, default)).Status);
        Assert.Equal(409, (await RunStore().SignalAsync(id, "approve", JsonNode.Parse("""{"ok":false}"""), "bob", now, default)).Status);
        Assert.Equal("succeeded", (await Turn(now))!.Value.Outcome);
        Assert.Equal(409, (await RunStore().SignalAsync(id, "approve", null, "bob", now, default)).Status); // finished run
    }

    [Fact] public async Task Concurrent_signals_have_one_winner()
    {
        var id = await StartFlow(WaitFlow);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => RunStore().SignalAsync(id, "approve", null, $"u{i}", now, default))));
        Assert.Equal(1, results.Count(x => x.Status == 201)); Assert.Equal(5, results.Count(x => x.Status == 409));
    }

    [Fact] public async Task Signal_payload_limit()
    {
        var id = await StartFlow(WaitFlow);
        var fits = JsonValue.Create(new string('x', FlowRunStore.MaxSignalBytes - 2)); // two quotes
        Assert.Equal(400, (await RunStore().SignalAsync(id, "approve", JsonValue.Create(new string('x', FlowRunStore.MaxSignalBytes - 1)), "ann", now, default)).Status);
        Assert.Equal(201, (await RunStore().SignalAsync(id, "approve", fits, "ann", now, default)).Status);
    }

    [Fact] public async Task Signal_for_unknown_job_or_name_is_404()
    {
        Assert.Equal(404, (await RunStore().SignalAsync(Guid.NewGuid(), "approve", null, "ann", now, default)).Status);
        var id = await StartFlow(WaitFlow);
        Assert.Equal(404, (await RunStore().SignalAsync(id, "aprove", null, "ann", now, default)).Status);
        Assert.Equal(404, (await RunStore().SignalAsync((await Add()).Id, "approve", null, "ann", now, default)).Status); // not a flow run
        Assert.Null(await RunStore().WaitsAsync(Guid.NewGuid(), default));
    }

    [Fact] public async Task Signals_are_deleted_with_their_job()
    {
        var id = await StartFlow(WaitFlow);
        await RunStore().SignalAsync(id, "approve", null, "ann", now, default);
        await using var db = factory.CreateDbContext();
        await db.Jobs.Where(x => x.Id == id).ExecuteDeleteAsync();
        Assert.Equal(0, await db.Set<FlowSignal>().CountAsync());
    }

    [Fact] public async Task Flows_upgrade_12_is_repeatable_and_preserves_flows()
    {
        var id = await StartFlow(WaitFlow, "keep");
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer() ? "DROP TABLE [dbo].[FlowSignals]" : "DROP TABLE \"FlowSignals\"");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal(("keep", id), ((await db.Set<FlowRecord>().SingleAsync()).Name, (await db.Jobs.SingleAsync()).Id));
        Assert.Equal(201, (await RunStore().SignalAsync(id, "approve", JsonNode.Parse("""{"ok":true}"""), "ann", now, default)).Status);
        db.Add(new FlowSignal { JobId = id, Name = "approve", CreatedUtc = now });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.Add(new FlowSignal { JobId = id, Name = "APPROVE", CreatedUtc = now }); await db.SaveChangesAsync(); // names are case-sensitive
        await db.Jobs.Where(x => x.Id == id).ExecuteDeleteAsync();
        Assert.Equal(0, await db.Set<FlowSignal>().CountAsync());
    }
}

public sealed class FlowWaitParserTests
{
    [Theory]
    [InlineData("""{"actions":[{"name":"a","type":"wait","signal":"s","timeoutSeconds":5},{"name":"b","type":"wait","signal":"s","timeoutSeconds":5}]}""", "signal")]
    [InlineData("""{"actions":[{"name":"a","type":"wait","timeoutSeconds":5}]}""", "signal")]
    [InlineData("""{"actions":[{"name":"a","type":"wait","signal":"child:x","timeoutSeconds":5}]}""", "signal")]
    [InlineData("""{"actions":[{"name":"a","type":"wait","signal":"s"}]}""", "timeoutSeconds")]
    [InlineData("""{"actions":[{"name":"a","type":"wait","signal":"s","timeoutSeconds":2678401}]}""", "timeoutSeconds")]
    [InlineData("""{"actions":[{"name":"a","type":"wait","signal":"s","timeoutSeconds":5,"onTimeout":"ignore"}]}""", "onTimeout")]
    [InlineData("""{"checkpoints":false,"actions":[{"name":"a","type":"wait","signal":"s","timeoutSeconds":5}]}""", "Suspend points need checkpoints")]
    public void Wait_validation(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<FlowValidationException>(() => FlowParser.Parse(json)).Message);
}
