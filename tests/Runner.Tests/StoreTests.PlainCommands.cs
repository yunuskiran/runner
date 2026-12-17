using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

/// <summary>Runs only against a live server provider: the single-round-trip commands do not exist on SQLite.</summary>
public sealed class ServerFactAttribute : FactAttribute
{
    public ServerFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_POSTGRES")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_MSSQL")))
            Skip = "Set TEST_POSTGRES or TEST_MSSQL to test single-round-trip provider commands";
    }
}

public sealed partial class StoreTests
{
    [ServerFact] public async Task Plain_claim_journals_attempt_and_start_log_atomically()
    {
        var added = await Add();
        var job = (await Claim())!;
        await using var db = factory.CreateDbContext();
        Assert.True(PlainJobCommands.Supported(db));
        var stored = await db.Jobs.SingleAsync(x => x.Id == added.Id);
        Assert.Equal((JobState.Running, job.LeaseToken, 1, "test-worker"), (stored.State, stored.LeaseToken, stored.Attempts, stored.Worker));
        var attempt = await db.Attempts.SingleAsync(x => x.Id == job.LeaseToken);
        Assert.Equal(("Running", 1, "test"), (attempt.Outcome, attempt.Attempt, attempt.JobType));
        Assert.Single(await db.JobLogs.Where(x => x.LeaseToken == job.LeaseToken && x.Message == "Execution started").ToListAsync());
    }

    [ServerFact] public async Task Plain_reclaim_closes_abandoned_attempt()
    {
        await Add();
        var first = (await Claim())!;
        var second = (await Claim(now.AddSeconds(31)))!;
        await using var db = factory.CreateDbContext();
        var abandoned = await db.Attempts.SingleAsync(x => x.Id == first.LeaseToken);
        Assert.Equal(("LeaseExpired", "lease_expired"), (abandoned.Outcome, abandoned.ErrorCode));
        Assert.True(abandoned.DurationMilliseconds >= 30000);
        Assert.Equal("Running", (await db.Attempts.SingleAsync(x => x.Id == second.LeaseToken)).Outcome);
    }

    [ServerFact] public async Task Plain_terminal_failure_writes_attempt_log_and_alert_together()
    {
        await Add(attempts: 1);
        var job = (await Claim())!;
        Assert.True(await store.CompleteAsync(job, now.AddSeconds(1), "boom", default));
        await using var db = factory.CreateDbContext();
        var stored = await db.Jobs.SingleAsync(x => x.Id == job.Id);
        Assert.Equal((JobState.DeadLetter, "boom", (Guid?)null), (stored.State, stored.ErrorCode, stored.LeaseToken));
        Assert.NotNull(stored.FinishedUtc);
        var attempt = await db.Attempts.SingleAsync(x => x.Id == job.LeaseToken);
        Assert.Equal(("DeadLetter", "boom"), (attempt.Outcome, attempt.ErrorCode));
        var alert = await db.Alerts.SingleAsync(x => x.Id == job.LeaseToken);
        Assert.Equal(("boom", "Pending", job.Id), (alert.ErrorCode, alert.DeliveryState, alert.JobId));
        Assert.Contains(await db.JobLogs.Where(x => x.LeaseToken == job.LeaseToken).Select(x => x.Message).ToListAsync(), m => m == "Execution DeadLetter: boom");
    }

    [ServerFact] public async Task Plain_retry_keeps_job_open_and_stores_result_only_on_success()
    {
        await Add(attempts: 3);
        var job = (await Claim())!;
        Assert.True(await store.CompleteAsync(job, now.AddSeconds(1), "transient", default, """{"ignored":true}"""));
        await using (var db = factory.CreateDbContext())
        {
            var stored = await db.Jobs.SingleAsync(x => x.Id == job.Id);
            Assert.Equal(JobState.Pending, stored.State); Assert.Null(stored.FinishedUtc); Assert.Null(stored.ResultJson);
            Assert.True(stored.AvailableUtc > now.AddSeconds(1));
            Assert.Equal("RetryScheduled", (await db.Attempts.SingleAsync(x => x.Id == job.LeaseToken)).Outcome);
            Assert.False(await db.Alerts.AnyAsync());
        }
        var retry = (await Claim(now.AddMinutes(10)))!;
        Assert.True(await store.CompleteAsync(retry, now.AddMinutes(10).AddSeconds(1), null, default, """{"ok":1}"""));
        await using var check = factory.CreateDbContext();
        var done = await check.Jobs.SingleAsync(x => x.Id == job.Id);
        Assert.Equal((JobState.Succeeded, 2), (done.State, done.Attempts));
        Assert.Contains("\"ok\"", done.ResultJson);
    }

    [ServerFact] public async Task Plain_completion_and_renewal_are_fenced_by_cancellation_and_expiry()
    {
        await Add();
        var job = (await Claim())!;
        Assert.True(await store.RenewAsync(job, now.AddSeconds(10), TimeSpan.FromSeconds(30), default));
        Assert.False(await store.RenewAsync(job, now.AddSeconds(41), TimeSpan.FromSeconds(30), default));
        await using (var db = factory.CreateDbContext())
            await db.Jobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CancellationRequested, true));
        Assert.False(await store.RenewAsync(job, now.AddSeconds(20), TimeSpan.FromSeconds(30), default));
        Assert.False(await store.CompleteAsync(job, now.AddSeconds(20), null, default));
        await using var check = factory.CreateDbContext();
        Assert.Equal("Running", (await check.Attempts.SingleAsync(x => x.Id == job.LeaseToken)).Outcome);
    }

    [ServerFact] public async Task Plain_enqueue_enforces_admission_limit_under_concurrency()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            await using var db = factory.CreateDbContext();
            var job = new Job { Type = "test", CreatedUtc = now, AvailableUtc = now, Payload = $$"""{"n":{{i}}}""" };
            Admission.SetOrder(job);
            return await PlainJobCommands.EnqueueAsync(db, job, 5, default);
        }));
        Assert.Equal(5, results.Count(x => x));
        await using var check = factory.CreateDbContext();
        Assert.Equal(5, await check.Jobs.CountAsync());
        var claimed = (await Claim())!;
        Assert.StartsWith("{\"n\":", claimed.Payload);
    }

    [ServerFact] public async Task Batched_heartbeat_registers_samples_clock_and_acknowledges_drain()
    {
        var clock = new ClusterClock(factory);
        var node = new NodeRegistry(factory, Microsoft.Extensions.Options.Options.Create(new RunnerOptions { InstanceName = "beat" }),
            Microsoft.Extensions.Options.Options.Create(new OperationOptions()), new HandlerCatalog([]), clock);
        await node.HeartbeatAsync(0, now, default); // First beat registers through the EF path.
        await node.HeartbeatAsync(3, now, default); // Later beats use the one-round-trip batch.
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.WorkerNodes.SingleAsync(x => x.Id == node.Id);
            Assert.Equal(3, row.ActiveJobs); Assert.Null(row.DrainAcknowledgedUtc); Assert.False(node.Draining);
            Assert.InRange((row.HeartbeatUtc - clock.UtcNow).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(5));
            var deadline = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await db.WorkerNodes.Where(x => x.Id == node.Id).ExecuteUpdateAsync(x => x.SetProperty(n => n.DrainRequested, true).SetProperty(n => n.DrainDeadlineUtc, deadline));
        }
        await node.HeartbeatAsync(1, now, default);
        Assert.True(node.Draining);
        Assert.Equal(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), node.DrainDeadlineUtc);
        await using var check = factory.CreateDbContext();
        Assert.NotNull((await check.WorkerNodes.SingleAsync(x => x.Id == node.Id)).DrainAcknowledgedUtc);
    }
}
