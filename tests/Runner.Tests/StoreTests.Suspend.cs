using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private async Task<Job> ReadJob(Guid id) { await using var db = factory.CreateDbContext(); return await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == id); }

    [Fact] public async Task Suspend_returns_job_to_pending_without_using_an_attempt()
    {
        await Add(attempts: 1); var job = (await Claim())!; var resume = now.AddHours(1);
        await store.SaveCheckpointAsync(job, "done", "1", default);
        Assert.True(await store.SuspendAsync(job, now, resume, "wait1", default));
        var read = await ReadJob(job.Id);
        Assert.Equal((JobState.Pending, 0, resume, null, null), (read.State, read.Attempts, read.AvailableUtc, read.LeaseToken, read.ErrorCode));
        Assert.Contains("done", (await store.LoadCheckpointsAsync(job.Id, default)).Keys);
        await using var db = factory.CreateDbContext();
        Assert.Equal("Suspended", (await db.Attempts.SingleAsync()).Outcome); Assert.Empty(await db.Alerts.ToListAsync());
        Assert.Contains(await db.JobLogs.Select(x => x.Message).ToListAsync(), x => x.StartsWith("Suspended until ", StringComparison.Ordinal) && x.EndsWith("at \"wait1\"", StringComparison.Ordinal));
        Assert.Null(await Claim(resume.AddSeconds(-1)));
        var again = (await Claim(resume))!; Assert.Equal(1, again.Attempts); // The only attempt is still available.
        Assert.True(await store.CompleteAsync(again, resume, null, default));
    }

    [Fact] public async Task Suspend_is_lease_fenced()
    {
        await Add(); var job = (await Claim())!;
        Assert.False(await store.SuspendAsync(job, now.AddSeconds(31), now.AddHours(1), "s", default));
        var next = (await Claim(now.AddSeconds(31)))!;
        Assert.False(await store.SuspendAsync(job, now.AddSeconds(32), now.AddHours(1), "s", default));
        var read = await ReadJob(job.Id); Assert.Equal((JobState.Running, next.LeaseToken, 2), (read.State, read.LeaseToken, read.Attempts));
    }

    [Fact] public async Task Suspend_releases_the_sequential_channel_lease()
    {
        await SeedPluginJobs(PluginExecutionMode.Sequential, 2);
        var first = (await Claim())!; Assert.Null(await Claim());
        Assert.True(await store.SuspendAsync(first, now, now.AddHours(1), "s", default));
        Assert.NotEqual(first.Id, (await Claim())!.Id);
    }

    [Fact] public async Task Suspend_drops_staged_work_through_participants()
    {
        var participant = new MarkerParticipant(work: true); var jobs = new JobStore(factory, participants: [participant]);
        await Add(); var job = (await Claim())!;
        Assert.True(await jobs.SuspendAsync(job, now, now.AddMinutes(1), "s", default)); Assert.Equal([JobState.Pending], participant.Calls);
    }

    private async Task<int> Wake(Guid id) { await using var db = factory.CreateDbContext(); return await JobStore.WakeAsync(db, id, now, default); }

    [Fact] public async Task Wake_moves_a_suspended_job_to_now_and_survives_a_race_with_suspend()
    {
        await Add(); var job = (await Claim())!;
        Assert.True(await store.SuspendAsync(job, now, now.AddHours(1), "s", default));
        Assert.Equal(1, await Wake(job.Id)); var resumed = (await Claim())!;
        Assert.Equal(1, await Wake(job.Id)); // Arrives while running: remembered.
        Assert.Equal((JobState.Running, resumed.LeaseToken), ((await ReadJob(job.Id)).State, (await ReadJob(job.Id)).LeaseToken));
        Assert.True(await store.SuspendAsync(resumed, now, now.AddHours(1), "s", default));
        var third = (await Claim())!;
        Assert.True(await store.SuspendAsync(third, now, now.AddHours(1), "s", default)); Assert.Null(await Claim()); // Used once.
        Assert.Equal(1, await Wake(job.Id)); Assert.True(await store.CompleteAsync((await Claim())!, now, null, default)); Assert.Equal(0, await Wake(job.Id));
    }

    private sealed class SuspendingHandler(DateTime resume) : IJobHandler
    { public string Type => "test"; public Task ExecuteAsync(JobContext context, CancellationToken ct) => throw new JobSuspendedException(resume, "wait1"); }

    [Fact] public async Task Suspend_is_what_the_worker_does_for_JobSuspendedException()
    {
        var resume = now.AddHours(1); var added = await Add();
        var options = Options.Create(new RunnerOptions { PollMilliseconds = 100 });
        await using var services = new ServiceCollection().AddSingleton(new SuspendingHandler(resume)).BuildServiceProvider();
        var catalog = new HandlerCatalog([new SuspendingHandler(resume)]);
        var nodes = new NodeRegistry(factory, options, Options.Create(new OperationOptions()), catalog);
        using var worker = new Worker(services.GetRequiredService<IServiceScopeFactory>(), store, catalog, options, NullLogger<Worker>.Instance, nodes,
            new QueueSignals(), new WorkflowService(factory), new ScheduleService(factory));
        await worker.StartAsync(default);
        for (var n = 0; n < 100 && (await ReadJob(added.Id)).AvailableUtc != resume; n++) await Task.Delay(100);
        await worker.StopAsync(default);
        var read = await ReadJob(added.Id); Assert.Equal((JobState.Pending, 0, resume), (read.State, read.Attempts, read.AvailableUtc));
    }
}
