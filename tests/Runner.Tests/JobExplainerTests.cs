using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Engine.Packaging;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private JobExplainer Explainer(bool packages = true) =>
        new(factory, Options.Create(new RunnerOptions()), Options.Create(new PackageOptions { Enabled = packages }));

    private async Task<JobExplanation> Why(Guid id, DateTime? at = null) => (await Explainer().ExplainAsync(id, at ?? now, default))!;

    private async Task Update(Guid id, Action<Job> change)
    {
        await using var db = factory.CreateDbContext();
        var job = await db.Jobs.SingleAsync(x => x.Id == id); change(job); await db.SaveChangesAsync();
    }

    private async Task<Job> AddPackageJob(string packageId = "invoice", bool enabled = true, PluginExecutionMode mode = PluginExecutionMode.Parallel,
        int? limit = null, string version = "1.0.0", string manifest = "{}")
    {
        await using var db = factory.CreateDbContext();
        db.PluginChannels.Add(new PluginChannel { PackageId = packageId, Enabled = enabled, ActiveVersion = version, ExecutionMode = mode, MaxConcurrency = limit });
        db.PluginPackages.Add(new PluginPackage { PackageId = packageId, Version = version, ManifestJson = manifest });
        var job = new Job { Type = PackageJobHandler.JobType, PackageId = packageId, PackageVersion = version, AvailableUtc = now.AddSeconds(-1), CreatedUtc = now };
        db.Jobs.Add(job); await db.SaveChangesAsync();
        return job;
    }

    private async Task AddNode(string id, bool draining = false, string[]? handlers = null, string[]? queues = null, string[]? tags = null, DateTime? heartbeat = null)
    {
        await using var db = factory.CreateDbContext();
        var caps = new NodeCapabilities("linux", "x64", "1.0.0", "0.1.0", [], tags ?? [], handlers ?? ["test", PackageJobHandler.JobType], queues ?? ["default"]);
        db.WorkerNodes.Add(new WorkerNode { Id = id, Name = id, StartedUtc = now, HeartbeatUtc = heartbeat ?? now, DrainRequested = draining,
            CapabilitiesJson = JsonSerializer.Serialize(caps, JsonSerializerOptions.Web) });
        await db.SaveChangesAsync();
    }

    [Fact] public async Task Why_unknown_job_is_null() => Assert.Null(await Explainer().ExplainAsync(Guid.NewGuid(), now, default));

    [Fact] public async Task Why_finished_jobs()
    {
        var job = await Add(attempts: 5);
        await Update(job.Id, j => { j.State = JobState.DeadLetter; j.Attempts = 5; j.ErrorCode = "handler_failed"; j.FinishedUtc = now; });
        Assert.Equal(("finished", "Finished: dead-lettered after 5 of 5 attempts (handler_failed)."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
        await Update(job.Id, j => { j.State = JobState.Succeeded; j.Attempts = 1; j.ErrorCode = null; });
        Assert.Equal("Finished: succeeded after 1 attempt.", (await Why(job.Id)).Message);
    }

    [Fact] public async Task Why_running_and_lease_expired()
    {
        await Add();
        var job = (await Claim())!; // lease until now + 30 s
        var running = await Why(job.Id);
        Assert.Equal(("running", $"Running on test-worker; lease until {now.AddSeconds(30):HH:mm:ss} UTC."), (running.Code, running.Message));
        var expired = await Why(job.Id, now.AddMinutes(1));
        Assert.Equal(("lease_expired", $"Lease expired at {now.AddSeconds(30):HH:mm:ss} UTC; the next claim recovers it."), (expired.Code, expired.Message));
    }

    [Fact] public async Task Why_cancellation_and_attempts()
    {
        var job = await Add(attempts: 2);
        await Update(job.Id, j => j.Attempts = 2);
        Assert.Equal(("attempts_exhausted", "No attempts left (2 of 2)."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
        await Update(job.Id, j => j.CancellationRequested = true);
        Assert.Equal(("cancellation_requested", "Cancellation requested; it will not start again."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
    }

    [Fact] public async Task Why_retry_not_due()
    {
        var job = await Add();
        await Update(job.Id, j => { j.Attempts = 1; j.AvailableUtc = now.AddMinutes(2); });
        var why = await Why(job.Id);
        Assert.Equal(("not_due", $"Retry scheduled at {now.AddMinutes(2):HH:mm:ss} UTC (in 2 min)."), (why.Code, why.Message));
        await Update(job.Id, j => j.Attempts = 0);
        Assert.Equal($"Scheduled for {now.AddMinutes(2):HH:mm:ss} UTC (in 2 min).", (await Why(job.Id)).Message);
    }

    [Fact] public async Task Why_waiting_for_dependency_names_the_step()
    {
        var first = await Add(); var second = await Add();
        await Update(first.Id, j => j.StepKey = "extract");
        await Update(second.Id, j => { j.State = JobState.Blocked; j.StepKey = "load"; });
        await using (var db = factory.CreateDbContext()) { db.JobDependencies.Add(new JobDependency { JobId = second.Id, DependsOnJobId = first.Id }); await db.SaveChangesAsync(); }
        var why = await Why(second.Id);
        Assert.Equal(("waiting_for_dependency", "Waiting for step \"extract\" to succeed."), (why.Code, why.Message));
        Assert.Equal([first.Id], (IEnumerable<Guid>)why.Detail["waitingFor"]!);
    }

    [Fact] public async Task Why_dependency_succeeded_but_not_promoted()
    {
        var first = await Add(); var second = await Add();
        await Update(first.Id, j => { j.State = JobState.Succeeded; j.StepKey = "extract"; });
        await Update(second.Id, j => j.State = JobState.Blocked);
        await using (var db = factory.CreateDbContext()) { db.JobDependencies.Add(new JobDependency { JobId = second.Id, DependsOnJobId = first.Id }); await db.SaveChangesAsync(); }
        Assert.Equal("Dependencies succeeded; it becomes pending on the next scheduler cycle.", (await Why(second.Id)).Message);
    }

    [Fact] public async Task Why_package_blockers()
    {
        var paused = await AddPackageJob("paused", enabled: false);
        Assert.Equal(("package_disabled", "Package \"paused\" is paused."), ((await Why(paused.Id)).Code, (await Why(paused.Id)).Message));
        Assert.Equal("Packages are disabled on this deployment.", (await Explainer(packages: false).ExplainAsync(paused.Id, now, default))!.Message);

        var full = await AddPackageJob("invoice", limit: 1);
        await using (var db = factory.CreateDbContext())
        {
            db.Jobs.Add(new Job { Type = PackageJobHandler.JobType, PackageId = "invoice", PackageVersion = "1.0.0", State = JobState.Running, LeaseUntilUtc = now.AddMinutes(1), CreatedUtc = now.AddMinutes(-5) });
            await db.SaveChangesAsync();
        }
        Assert.Equal(("package_concurrency_full", "Package \"invoice\" is at its concurrency limit (1/1 running)."), ((await Why(full.Id)).Code, (await Why(full.Id)).Message));

        var sequential = await AddPackageJob("ledger", mode: PluginExecutionMode.Sequential);
        await using (var db = factory.CreateDbContext())
            await db.PluginChannels.Where(x => x.PackageId == "ledger").ExecuteUpdateAsync(s => s.SetProperty(x => x.ExecutionLeaseUtc, now.AddMinutes(3)));
        Assert.Equal(("package_sequential_busy", $"Package \"ledger\" runs one job at a time; another is running until {now.AddMinutes(3):HH:mm:ss} UTC."),
            ((await Why(sequential.Id)).Code, (await Why(sequential.Id)).Message));
    }

    [Fact] public async Task Why_lists_every_blocker_in_order()
    {
        var job = await AddPackageJob("paused", enabled: false);
        await Update(job.Id, j => j.AvailableUtc = now.AddMinutes(5));
        var why = await Why(job.Id);
        Assert.Equal("not_due", why.Code);
        Assert.Equal(["not_due", "package_disabled"], why.Blockers.Select(x => x.Code));
    }

    [Fact] public async Task Why_node_blockers()
    {
        var job = await Add();
        await AddNode("old", heartbeat: now.AddMinutes(-10));
        Assert.Equal(("no_live_node", "No worker node has sent a heartbeat in the last 35 s."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
        await AddNode("reports", handlers: ["report"]);
        Assert.Equal(("no_capable_node", "No live node handles type \"test\" on queue \"default\"."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
        await AddNode("draining", draining: true);
        Assert.Equal(("all_nodes_draining", "Every live node that can run it is draining."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
        await AddNode("ok");
        Assert.Equal("ready", (await Why(job.Id)).Code);
    }

    [Fact] public async Task Why_no_capable_node_for_package_version()
    {
        var job = await AddPackageJob("gpu.report", manifest: """{"schemaVersion":1,"requiredTags":["gpu"]}""");
        await AddNode("cpu");
        Assert.Equal(("no_capable_node", "No live node can run package \"gpu.report\" version 1.0.0."), ((await Why(job.Id)).Code, (await Why(job.Id)).Message));
        await AddNode("gpu", tags: ["gpu"]);
        Assert.Equal("ready", (await Why(job.Id)).Code);
    }

    [Fact] public async Task Why_ready_counts_jobs_ahead()
    {
        for (var i = 0; i < 3; i++) await Add();
        var job = await Add();
        await Update(job.Id, j => j.PriorityUtc = now.AddYears(1));
        var why = await Why(job.Id);
        Assert.Equal(("ready", "Ready to start; 3 eligible jobs are ahead of it."), (why.Code, why.Message));
    }

    [Fact] public async Task Why_lease_expired_on_last_attempt_or_cancelled()
    {
        var job = await Add(attempts: 1);
        await Claim();
        var why = await Why(job.Id, now.AddMinutes(1));
        Assert.Equal(("lease_expired", $"Lease expired at {now.AddSeconds(30):HH:mm:ss} UTC; it will be dead-lettered on the next scheduler cycle."), (why.Code, why.Message));
        await Update(job.Id, j => { j.MaxAttempts = 5; j.CancellationRequested = true; });
        Assert.Equal($"Lease expired at {now.AddSeconds(30):HH:mm:ss} UTC; it will be cancelled on the next scheduler cycle.", (await Why(job.Id, now.AddMinutes(1))).Message);
    }

    [Fact] public async Task Why_tolerates_nodes_with_empty_capabilities()
    {
        await using (var db = factory.CreateDbContext())
        {
            db.WorkerNodes.Add(new WorkerNode { Id = "blank", Name = "blank", StartedUtc = now, HeartbeatUtc = now, CapabilitiesJson = "{}" });
            await db.SaveChangesAsync();
        }
        var job = await Add();
        Assert.Equal("no_capable_node", (await Why(job.Id)).Code);
        var package = await AddPackageJob(manifest: "{\"requiredTags\":[\"gpu\"]}");
        await AddNode("full");
        Assert.Equal("no_capable_node", (await Why(package.Id)).Code);
    }

    [Fact] public async Task Why_agrees_with_claim()
    {
        // For each state the explainer's "ready" must match whether a real claim takes the job.
        async Task Check(Job job)
        {
            var why = await Why(job.Id);
            // An expired lease with attempts left is claimable by design ("the next claim recovers it").
            var ready = why.Code == "ready" || why.Message.EndsWith("the next claim recovers it.", StringComparison.Ordinal);
            var claimed = await Claim();
            Assert.Equal(ready, claimed?.Id == job.Id);
            await using var db = factory.CreateDbContext();
            await db.Jobs.ExecuteDeleteAsync(); await db.PluginChannels.ExecuteDeleteAsync(); await db.PluginPackages.ExecuteDeleteAsync();
        }
        await Check(await Add());
        var later = await Add(); await Update(later.Id, j => j.AvailableUtc = now.AddMinutes(1)); await Check(later);
        await Check(await AddPackageJob("paused", enabled: false));
        var full = await AddPackageJob("invoice", limit: 1);
        await using (var db = factory.CreateDbContext())
        {
            db.Jobs.Add(new Job { Type = PackageJobHandler.JobType, PackageId = "invoice", PackageVersion = "1.0.0", State = JobState.Running, LeaseUntilUtc = now.AddMinutes(1) });
            await db.SaveChangesAsync();
        }
        await Check(full);
        await Check(await AddPackageJob("free"));
        var cancelled = await Add(); await Update(cancelled.Id, j => j.CancellationRequested = true); await Check(cancelled);
        var spent = await Add(attempts: 2); await Update(spent.Id, j => j.Attempts = 2); await Check(spent);
        var blocked = await Add(); await Update(blocked.Id, j => j.State = JobState.Blocked); await Check(blocked);
        var expired = await Add(); await Update(expired.Id, j => { j.State = JobState.Running; j.Attempts = 1; j.LeaseToken = Guid.NewGuid(); j.LeaseUntilUtc = now.AddSeconds(-1); });
        await Check(expired);
        var last = await Add(attempts: 1); await Update(last.Id, j => { j.State = JobState.Running; j.Attempts = 1; j.LeaseToken = Guid.NewGuid(); j.LeaseUntilUtc = now.AddSeconds(-1); });
        await Check(last);
    }

    [Fact] public async Task Why_agrees_with_node_claim()
    {
        // Production workers claim through their node; placement must agree with the explainer.
        async Task Check(Job job, Func<NodeRegistry, Task>? arrange = null)
        {
            var node = Node(); await node.HeartbeatAsync(0, now, default);
            if (arrange is not null) await arrange(node);
            var ready = (await Why(job.Id)).Code == "ready";
            var claimed = await store.ClaimForNodeAsync(node, now, TimeSpan.FromSeconds(30), default);
            Assert.Equal(ready, claimed?.Id == job.Id);
            await using var db = factory.CreateDbContext();
            await db.Jobs.ExecuteDeleteAsync(); await db.PluginChannels.ExecuteDeleteAsync(); await db.PluginPackages.ExecuteDeleteAsync();
            await db.WorkerNodes.ExecuteDeleteAsync();
        }
        await Check(await Add());
        await Check(await Add(), async node =>
        {
            await using var db = factory.CreateDbContext();
            await db.WorkerNodes.Where(x => x.Id == node.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DrainRequested, true));
        });
        var finance = await Add(); await Update(finance.Id, j => j.Queue = "finance"); await Check(finance);
        await Check(await AddPackageJob("free"));
        var gpu = await AddPackageJob("gpu.report", manifest: "{\"requiredTags\":[\"gpu\"]}");
        await Check(gpu);
    }
}
