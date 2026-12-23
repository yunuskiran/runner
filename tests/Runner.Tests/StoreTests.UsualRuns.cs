using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Runner.Contracts;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private readonly RunMeasures measures = new();
    private JobStore Watching => new(factory, participants: [new UsualRunParticipant(measures)]);
    private DateTime at;

    /// <summary>One "Run now" of a schedule that takes some seconds and reports what it did.</summary>
    private async Task<Guid> RunOnce(Schedule s, double seconds, double sql, string[]? warnings = null, string? error = null)
    {
        at = at == default ? now : at.AddMinutes(1);
        var id = (await Schedules().RunNowAsync(s.Id, at, default)).JobId!.Value;
        var job = (await store.ClaimAsync("w", at, TimeSpan.FromHours(5), default))!; Assert.Equal(id, job.Id);
        measures.Begin(job);
        await new RunMeasureOperation(measures).InvokeAsync(new HostCall(job), JsonSerializer.Serialize(new { measures = new { sqlCommands = sql }, warnings = warnings ?? [] }), default);
        Assert.True(await Watching.CompleteAsync(job, at.AddSeconds(seconds), error, default));
        measures.End(job); Assert.False(measures.Has(job)); return id;
    }
    private async Task<Schedule> Learned(int runs = 12)
    {
        var s = await AddSchedule(x => { x.WatchUnusual = true; x.MaxAttempts = 1; x.NextUtc = now.AddYears(1); });
        for (var i = 0; i < runs; i++) await RunOnce(s, 360 + i * 10, 330 + i);
        return s;
    }

    [Fact] public async Task Successful_run_that_did_almost_nothing_raises_one_alert_that_can_be_accepted()
    {
        var s = await Learned();
        await using var db = factory.CreateDbContext(); Assert.Empty(await db.Alerts.ToListAsync());
        var id = await RunOnce(s, 4, 2);
        var alert = await db.Alerts.AsNoTracking().SingleAsync(); Assert.Equal((id, (Guid?)s.Id, "unusual_run", false), (alert.JobId, alert.ScheduleId, alert.ErrorCode, alert.Acknowledged));
        var details = (await Schedules().GetAsync(s.Id, 0, default))!; var run = details.Runs[0];
        Assert.Equal(["Took 4 s; usually 6 min 10 s to 7 min 40 s", "Ran 2 SQL commands; usually 331 to 340"], run.Unusual!); Assert.Equal((12, false, 2d), (details.LearnedRuns, run.Accepted, run.Measures!["sqlCommands"]));
        Assert.Contains("Ran 2 SQL commands", (await db.JobLogs.SingleAsync(x => x.JobId == id && x.Level == "Warning")).Message);
        await RunOnce(s, 5, 3); Assert.Equal(2, await db.Alerts.CountAsync()); // it stays unusual until somebody says otherwise
        Assert.True(await Schedules().AcceptRunAsync(s.Id, id, default)); Assert.False(await Schedules().AcceptRunAsync(s.Id, Guid.NewGuid(), default));
        Assert.True((await db.Alerts.AsNoTracking().SingleAsync(x => x.JobId == id)).Acknowledged);
        await RunOnce(s, 5, 3); Assert.Equal(2, await db.Alerts.CountAsync());
        Assert.Equal(14, (await Schedules().GetAsync(s.Id, 0, default))!.LearnedRuns);
    }

    [Fact] public async Task Unwatched_failed_and_first_runs_are_quiet_and_switching_off_forgets()
    {
        await using var db = factory.CreateDbContext();
        var plain = await AddSchedule(x => x.NextUtc = now.AddYears(1)); await RunOnce(plain, 5, 5); Assert.Equal(0, await db.RunMeasurements.CountAsync());
        var s = await Learned(9); await RunOnce(s, 1, 0); Assert.Equal(0, await db.Alerts.CountAsync()); // still learning
        await RunOnce(s, 1, 0, error: "handler_failed"); Assert.Equal(10, await db.RunMeasurements.CountAsync());
        Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(s.Id, Edit(s) with { Name = "x" }, 0, now, default)); // an older client does not send it
        Assert.Equal(10, (await Schedules().GetAsync(s.Id, 0, default))!.LearnedRuns);
        Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(s.Id, Edit(s) with { WatchUnusual = false }, 1, now, default));
        Assert.Equal(0, await db.RunMeasurements.CountAsync());
    }

    [Fact] public async Task New_warning_is_reported_once()
    {
        var s = await Learned(); await using var db = factory.CreateDbContext();
        var id = await RunOnce(s, 400, 335, ["Customer 41 was skipped", "Customer 42 was skipped"]);
        Assert.Equal(["New warning: Customer 41 was skipped"], (await Schedules().GetAsync(s.Id, 0, default))!.Runs[0].Unusual!);
        await RunOnce(s, 400, 335, ["Customer 77 was skipped"]); Assert.Equal(1, await db.Alerts.CountAsync());
        Assert.DoesNotContain("Customer", (await db.RunMeasurements.SingleAsync(x => x.JobId == id)).WarningsJson!);
    }

    [Fact] public async Task Waiting_time_of_a_suspended_run_does_not_count()
    {
        var s = await Learned(0); var store = Watching;
        await Schedules().RunNowAsync(s.Id, now, default); var job = (await Claim())!; measures.Begin(job);
        Assert.True(await store.SuspendAsync(job, now.AddSeconds(3), now.AddHours(2), "wait", default)); measures.End(job);
        job = (await Claim(now.AddHours(3)))!; measures.Begin(job); Assert.True(await store.CompleteAsync(job, now.AddHours(3).AddSeconds(4), null, default));
        var run = (await Schedules().GetAsync(s.Id, 0, default))!.Runs[0]; Assert.InRange(Assert.Single(run.Measures!).Value, 6990, 7010);
    }

    [Fact] public async Task Lost_lease_records_no_measurement()
    {
        var s = await Learned(0); await Schedules().RunNowAsync(s.Id, now, default); var job = (await Claim())!; measures.Begin(job);
        Assert.False(await Watching.CompleteAsync(job, now.AddSeconds(31), null, default));
        await using var db = factory.CreateDbContext(); Assert.Equal(0, await db.RunMeasurements.CountAsync());
    }

    [Fact] public async Task Learned_runs_outlive_retention_but_stay_bounded()
    {
        var s = await AddSchedule(x => x.WatchUnusual = true); await using var db = factory.CreateDbContext();
        db.RunMeasurements.AddRange(Enumerable.Range(1, UsualRuns.Kept + 60).Select(i => new RunMeasurement { JobId = Guid.NewGuid(), ScheduleId = s.Id, FinishedUtc = now.AddDays(-i * 7) }));
        db.RunMeasurements.Add(new RunMeasurement { JobId = Guid.NewGuid(), ScheduleId = Guid.NewGuid(), FinishedUtc = now }); await db.SaveChangesAsync();
        await store.MaintainAsync(now, 14, default);
        Assert.Equal((UsualRuns.Kept, now.AddDays(-UsualRuns.Kept * 7)), (await db.RunMeasurements.CountAsync(), await db.RunMeasurements.MinAsync(x => x.FinishedUtc)));
        Assert.True(await Schedules().DeleteAsync(s.Id, default)); Assert.Equal(0, await db.RunMeasurements.CountAsync());
    }

    [Fact] public async Task Usual_runs_upgrade_preserves_schedules_and_is_repeatable()
    {
        var s = await AddSchedule(x => x.Name = "kept"); await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"RunMeasurements\"; ALTER TABLE \"Schedules\" DROP COLUMN \"WatchUnusual\";");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        var read = await db.Schedules.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, "kept", false), (read.Id, read.Name, read.WatchUnusual));
        await db.Schedules.ExecuteUpdateAsync(x => x.SetProperty(y => y.WatchUnusual, true)); read.WatchUnusual = true; await RunOnce(read, 5, 5);
        Assert.Equal(1, await db.RunMeasurements.CountAsync());
    }

    [Theory]
    [InlineData(100, 100, 100, false)] [InlineData(100, 40, 100, false)] [InlineData(100, 30, 100, true)] [InlineData(100, 0, 100, true)]
    [InlineData(1, 0, 1, true)] [InlineData(0, 4, 0, false)] [InlineData(0, 50, 0, true)] [InlineData(100, 250, 100, false)] [InlineData(100, 400, 100, true)]
    [InlineData(0, 100, 100, false)] [InlineData(3, 0, 8, true)] // weekend and weekday runs differ; zero was never usual
    public void Only_clear_deviations_are_unusual(double even, double value, double odd, bool unusual)
    {
        var history = Enumerable.Range(0, 20).Select(i => new UsualRuns.Sample(new Dictionary<string, double> { ["rows"] = i % 2 == 0 ? even : odd }, [], true)).ToList();
        Assert.Equal(unusual, UsualRuns.Compare(new Dictionary<string, double> { ["rows"] = value }, null, history).Count == 1);
    }

    [Fact] public void Statistics_text_and_requests_are_checked()
    {
        Assert.Equal(UsualRuns.Normalize("12:30:01 file 5f0c1a2b9 of 8a8c4a52-0f1e-4c51-9a43-0a7a5d0e6c11 missing"), UsualRuns.Normalize("09:02:44 file 77aa10bc of 11111111-0f1e-4c51-9a43-0a7a5d0e6c11 missing"));
        Assert.NotEqual(UsualRuns.Normalize("disk full"), UsualRuns.Normalize("file missing"));
        var operation = new RunMeasureOperation(new()); var call = new HostCall(new Job { LeaseToken = Guid.NewGuid() });
        foreach (var bad in new[] { "{", "null", """{"measures":{"a=b":1}}""", """{"measures":{"rows":-1}}""", """{"measures":{"duration":1}}""", """{"warnings":[null]}""" })
            Assert.Equal("invalid_measure", Assert.Throws<JobExecutionException>(() => { operation.InvokeAsync(call, bad, default).GetAwaiter().GetResult(); }).Code);
    }
}
