using Microsoft.EntityFrameworkCore;
using Runner.Contracts;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    [Fact] public async Task Suspend_returns_job_to_pending_without_using_an_attempt()
    {
        var added = await Add();
        var job = (await Claim())!;
        await store.SaveCheckpointAsync(job, "step1", "{\"ok\":true}", default);
        Assert.True(await store.SuspendAsync(job, now, now.AddHours(1), "wait1", default));
        await using var db = factory.CreateDbContext();
        var saved = await db.Jobs.SingleAsync(x => x.Id == added.Id);
        Assert.Equal((JobState.Pending, 0, now.AddHours(1)), (saved.State, saved.Attempts, saved.AvailableUtc));
        Assert.Null(saved.LeaseToken); Assert.Null(saved.LeaseUntilUtc); Assert.Null(saved.FinishedUtc);
        Assert.Equal("{\"ok\":true}", (await store.LoadCheckpointsAsync(added.Id, default))["step1"]);
        Assert.Equal("Suspended", (await db.Attempts.SingleAsync(x => x.JobId == added.Id)).Outcome);
        Assert.Contains(await db.JobLogs.Where(x => x.JobId == added.Id).Select(x => x.Message).ToListAsync(),
            m => m == $"Suspended until {now.AddHours(1):yyyy-MM-dd HH:mm:ss} UTC at \"wait1\"");
        Assert.Equal(0, await db.Alerts.CountAsync());
        Assert.Null(await Claim(now.AddMinutes(59)));
        Assert.Equal(1, (await Claim(now.AddHours(1)))!.Attempts);
    }

    [Fact] public async Task Suspend_is_lease_fenced()
    {
        await Add();
        var job = (await Claim())!;
        var stale = new Job { Id = job.Id, Type = job.Type, Attempts = job.Attempts, MaxAttempts = job.MaxAttempts, LeaseToken = Guid.NewGuid() };
        Assert.False(await store.SuspendAsync(stale, now, now.AddHours(1), "x", default));
        Assert.False(await store.SuspendAsync(job, now.AddMinutes(1), now.AddHours(1), "x", default));
        await using var db = factory.CreateDbContext();
        Assert.Equal(JobState.Running, (await db.Jobs.SingleAsync()).State);
    }

    [Fact] public async Task Suspend_releases_the_sequential_channel_lease()
    {
        await SeedPluginJobs(PluginExecutionMode.Sequential, 2, "package.one");
        var first = (await Claim())!;
        Assert.Null(await Claim());
        Assert.True(await store.SuspendAsync(first, now, now.AddHours(1), "x", default));
        var second = (await Claim())!;
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact] public async Task Wake_moves_a_suspended_job_to_now()
    {
        await Add();
        var job = (await Claim())!;
        await store.SuspendAsync(job, now, now.AddHours(1), "x", default);
        await using (var db = factory.CreateDbContext()) Assert.Equal(1, await JobStore.WakeAsync(db, job.Id, now.AddSeconds(5), default));
        Assert.Equal(job.Id, (await Claim(now.AddSeconds(5)))!.Id);
        await using (var db = factory.CreateDbContext())
        {
            var before = (await db.Jobs.AsNoTracking().SingleAsync()).AvailableUtc;
            Assert.Equal(1, await JobStore.WakeAsync(db, job.Id, now.AddSeconds(6), default)); // running: locked, not changed
            Assert.Equal(before, (await db.Jobs.AsNoTracking().SingleAsync()).AvailableUtc);
            Assert.Equal(0, await JobStore.WakeAsync(db, Guid.NewGuid(), now, default));
        }
    }
}
