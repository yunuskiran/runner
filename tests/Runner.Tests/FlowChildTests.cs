using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

/// <summary>Child flows: one pinned child run per step, the parent suspends and the child's completion wakes it.</summary>
public sealed partial class StoreTests
{
    private const string ParentFlow = """
        {"actions":[{"name":"sub","type":"flow","flow":"child","version":1,"input":{"id":"{{run.id}}"}},
                    {"name":"after","type":"compose","value":"{{actions.sub.status}}"}]}
        """;

    private async Task<Guid> StartParent(string childDefinition = """{"actions":[{"name":"a","type":"compose","value":1}]}""", int childAttempts = 0)
    {
        await using (var db = factory.CreateDbContext())
        {
            db.Set<FlowRecord>().Add(new FlowRecord { Name = "child", Version = 1, DefinitionJson = childDefinition });
            await db.SaveChangesAsync();
        }
        var id = await StartFlow(ParentFlow, "parent");
        Assert.Equal((id, "suspended"), ((await Turn(now))!.Value.Job.Id, (await Row(id)).State == JobState.Pending ? "suspended" : "other"));
        if (childAttempts > 0)
        {
            await using var db = factory.CreateDbContext();
            await db.Jobs.Where(x => x.Id != id).ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxAttempts, childAttempts));
        }
        return id;
    }

    private async Task<Job> ChildOf(Guid parent) { await using var db = factory.CreateDbContext(); return await db.Jobs.AsNoTracking().SingleAsync(x => x.Id != parent); }

    [Fact] public async Task Child_flow_enqueues_once_and_suspends()
    {
        var id = await StartParent();
        var child = await ChildOf(id);
        Assert.Equal($"child:{id}:sub", child.IdempotencyKey);
        var payload = JsonNode.Parse(child.Payload)!;
        Assert.Equal(("child", 1, id.ToString()), (payload["flow"]!.GetValue<string>(), payload["version"]!.GetValue<int>(), payload["input"]!["id"]!.GetValue<string>()));
        Assert.Equal((id, 1), (payload["parent"]!["jobId"]!.GetValue<Guid>(), payload["parent"]!["depth"]!.GetValue<int>()));
        Assert.Equal((JobState.Pending, now.AddMinutes(5)), ((await Row(id)).State, (await Row(id)).AvailableUtc));
        // The fallback check runs while the child is still pending: same child, suspended again.
        await using (var db = factory.CreateDbContext()) await db.Jobs.Where(x => x.Id == child.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.AvailableUtc, now.AddDays(1)));
        Assert.Equal((id, "suspended"), ((await Turn(now.AddMinutes(5)))!.Value.Job.Id, (await Row(id)).State == JobState.Pending ? "suspended" : "other"));
        Assert.Equal((child.Id, now.AddMinutes(10)), ((await ChildOf(id)).Id, (await Row(id)).AvailableUtc));
        Assert.Empty((await RunStore().WaitsAsync(id, default))!); // not an operator-facing wait
    }

    [Fact] public async Task Child_success_wakes_parent_and_its_result_is_the_step_output()
    {
        var id = await StartParent();
        Assert.Equal("succeeded", (await Turn(now.AddSeconds(3)))!.Value.Outcome);
        Assert.Equal(now.AddSeconds(3), (await Row(id)).AvailableUtc);
        var parent = await Turn(now.AddSeconds(3));
        Assert.Equal((id, "succeeded"), (parent!.Value.Job.Id, parent.Value.Outcome));
        var output = (await StepOutput(id, "sub"))!;
        Assert.Equal(("Succeeded", 1), (output["status"]!.GetValue<string>(), output["executedActions"] is null ? 0 : 1));
    }

    [Fact] public async Task Child_finishing_before_the_parent_suspends_wakes_it_at_once()
    {
        await using (var db = factory.CreateDbContext())
        {
            db.Set<FlowRecord>().Add(new FlowRecord { Name = "child", Version = 1, DefinitionJson = """{"actions":[{"name":"a","type":"compose","value":1}]}""" });
            await db.SaveChangesAsync();
        }
        var id = await StartFlow(ParentFlow, "parent");
        await Turn(now, async () => Assert.Equal("succeeded", (await Turn(now))!.Value.Outcome));
        Assert.Equal(now, (await Row(id)).AvailableUtc);
        Assert.Equal("succeeded", (await Turn(now))!.Value.Outcome);
    }

    [Fact] public async Task Child_retry_does_not_wake_and_dead_letter_fails_the_step()
    {
        var id = await StartParent("""{"actions":[{"name":"no","type":"fail","code":"broken"}]}""", childAttempts: 2);
        Assert.Equal("flow_fail_broken", (await Turn(now))!.Value.Outcome); // retry scheduled
        Assert.Equal(now.AddMinutes(5), (await Row(id)).AvailableUtc);
        Assert.Equal("flow_fail_broken", (await Turn(now.AddMinutes(2)))!.Value.Outcome); // dead-letter
        Assert.Equal(now.AddMinutes(2), (await Row(id)).AvailableUtc);
        Assert.Equal((id, "flow_child_failed"), ((await Row(id)).Id, (await Turn(now.AddMinutes(2)))!.Value.Outcome));
    }

    [Fact] public async Task Requeued_child_can_finish_a_second_time()
    {
        var id = await StartParent("""{"actions":[{"name":"no","type":"fail","code":"broken"}]}""", childAttempts: 1);
        Assert.Equal("flow_fail_broken", (await Turn(now))!.Value.Outcome);
        var child = await ChildOf(id);
        await using (var db = factory.CreateDbContext())
        {
            await db.Jobs.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.AvailableUtc, now.AddDays(1)));
            await db.Jobs.Where(x => x.Id == child.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.State, JobState.Pending).SetProperty(x => x.Attempts, 0).SetProperty(x => x.AvailableUtc, now));
        }
        Assert.Equal((child.Id, "flow_fail_broken"), ((await Turn(now))!.Value is var t ? t.Job.Id : default, (await Row(child.Id)).ErrorCode));
        Assert.Equal(JobState.DeadLetter, (await Row(child.Id)).State);
    }

    [Fact] public async Task Child_completes_when_its_parent_is_gone()
    {
        var id = await StartParent();
        await using (var db = factory.CreateDbContext()) await db.Jobs.Where(x => x.Id == id).ExecuteDeleteAsync();
        Assert.Equal("succeeded", (await Turn(now))!.Value.Outcome);
    }

    [Fact] public async Task Child_depth_limit()
    {
        await StartFlow(ParentFlow, "parent");
        await AddFlow("child");
        await using var db = factory.CreateDbContext();
        await db.Jobs.ExecuteDeleteAsync();
        async Task<string> RunAt(int depth)
        {
            var launch = await Launcher().EnqueueAsync(db, "parent", 1, null, null, new FlowParent(Guid.NewGuid(), "x", depth), now, default);
            Assert.Equal(201, launch.Status);
            return (await Turn(now))!.Value.Outcome;
        }
        Assert.Equal("flow_child_depth", await RunAt(5));
        await db.Jobs.ExecuteDeleteAsync();
        Assert.Equal("suspended", await RunAt(4));
        Assert.Equal(400, (await Launcher().EnqueueAsync(db, "parent", 1, null, null, new FlowParent(Guid.NewGuid(), "x", 0), now, default)).Status);
        Assert.Equal(400, (await Launcher().EnqueueAsync(db, "parent", 1, null, null, new FlowParent(Guid.NewGuid(), "x", 6), now, default)).Status);
    }

    [Fact] public async Task Long_child_paths_still_get_a_bounded_key()
    {
        var id = Guid.NewGuid();
        var path = string.Join('.', Enumerable.Repeat(new string('a', 60), 4));
        Assert.True(FlowRunStore.ChildKey(id, path).Length <= 160);
        Assert.NotEqual(FlowRunStore.ChildKey(id, path), FlowRunStore.ChildKey(id, path + "b"));
        Assert.Equal($"child:{id}:sub", FlowRunStore.ChildKey(id, "sub"));
        await Task.CompletedTask;
    }

    [Fact] public async Task Missing_child_version_is_reported_at_registration()
    {
        await using var db = factory.CreateDbContext();
        var flow = FlowParser.Parse(ParentFlow);
        Assert.Contains("child v1", await FlowRunStore.MissingChildAsync(db, flow, default));
        await AddFlow("child", enabled: false);
        Assert.Contains("child v1", await FlowRunStore.MissingChildAsync(db, flow, default));
        await db.Set<FlowRecord>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, true));
        Assert.Null(await FlowRunStore.MissingChildAsync(db, flow, default));
    }
}

public sealed class FlowChildParserTests
{
    [Theory]
    [InlineData("""{"actions":[{"name":"a","type":"flow","version":1}]}""", "'flow'")]
    [InlineData("""{"actions":[{"name":"a","type":"flow","flow":"{{input.x}}","version":1}]}""", "'flow'")]
    [InlineData("""{"actions":[{"name":"a","type":"flow","flow":"child"}]}""", "'version'")]
    [InlineData("""{"actions":[{"name":"a","type":"flow","flow":"child","version":0}]}""", "'version'")]
    [InlineData("""{"actions":[{"name":"a","type":"flow","flow":"child","version":1,"input":[1]}]}""", "'input'")]
    [InlineData("""{"checkpoints":false,"actions":[{"name":"a","type":"flow","flow":"child","version":1}]}""", "Suspend points need checkpoints")]
    public void Child_validation(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<FlowValidationException>(() => FlowParser.Parse(json)).Message);
}
