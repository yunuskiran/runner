using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
using Runner.Operations;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private const string Dated = """{"settings":{"Report:Day":"{date:yesterday}"}}""";
    private static readonly DateTime Noon = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
    private static string DayIn(Job job) => job.Payload.Split('"')[^2];
    private async Task Finish(JobState state = JobState.Succeeded) { await using var db = factory.CreateDbContext(); await db.Jobs.Where(x => x.State == JobState.Pending).ExecuteUpdateAsync(x => x.SetProperty(y => y.State, state)); }

    [Fact] public async Task A_job_receives_the_date_of_its_occurrence_in_the_time_zone_of_the_schedule()
    {
        var due = new DateTime(2026, 12, 15, 21, 30, 0, DateTimeKind.Utc); // 16 December 00:30 in Istanbul
        var s = await AddSchedule(x => { x.Payload = Dated; x.Cron = "30 0 * * *"; x.TimeZoneId = "Europe/Istanbul"; x.NextUtc = due; });
        Assert.Equal(1, await store.DispatchSchedulesAsync(due.AddSeconds(5), default));
        await using var db = factory.CreateDbContext(); Assert.Equal("2026-12-15", DayIn(await db.Jobs.AsNoTracking().SingleAsync()));
        await Finish(); await Schedules().RunNowAsync(s.Id, due.AddHours(-1), default); Assert.Equal("2026-12-14", DayIn(await db.Jobs.AsNoTracking().SingleAsync(x => x.State == JobState.Pending)));
        Assert.Equal(Dated, (await db.Schedules.AsNoTracking().SingleAsync()).Payload);
    }

    [Fact] public async Task Catching_up_gives_every_missed_day_its_own_date()
    {
        await AddSchedule(x => { x.Payload = Dated; x.Cron = "0 9 * * *"; x.MisfirePolicy = "CatchUp"; x.NextUtc = Noon.Date.AddDays(-2).AddHours(9); });
        for (var i = 0; i < 3; i++) await store.DispatchSchedulesAsync(Noon, default);
        await using var db = factory.CreateDbContext(); Assert.Equal(["2026-12-13", "2026-12-14", "2026-12-15"], (await db.Jobs.AsNoTracking().ToListAsync()).Select(DayIn).Order());
    }

    [Fact] public async Task A_range_runs_day_after_day_even_when_one_fails()
    {
        var s = await AddSchedule(x => { x.Payload = Dated; x.Cron = "0 9 * * 1-5"; x.NextUtc = Noon.AddDays(1); }); var service = Schedules(); await using var db = factory.CreateDbContext();
        var planned = await service.RangeAsync(s.Id, new(2026, 12, 11), new(2026, 12, 15), false, Noon, default);
        Assert.Equal([(11, "2026-12-10"), (14, "2026-12-13"), (15, "2026-12-14")], planned!.Select(x => (x.Day.Day, x.Values.Single().Value))); Assert.Equal(0, await db.Jobs.CountAsync());
        Assert.Equal((ScheduleChange.Done, 3), await service.RunRangeAsync(s.Id, new(2026, 12, 11), new(2026, 12, 15), false, Noon, default));
        Assert.Equal(ScheduleChange.Busy, (await service.RunRangeAsync(s.Id, new(2026, 12, 11), new(2026, 12, 15), false, Noon, default)).Change); // A second click.
        Assert.True((await store.BackgroundWorkAsync(Noon, default)).Schedules);
        Assert.Equal(1, (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.DispatchSchedulesAsync(Noon, default)))).Sum());
        Assert.Equal(0, await store.DispatchSchedulesAsync(Noon.AddMinutes(1), default));
        Assert.Equal(["Waiting", "Waiting", "Pending"], (await service.GetAsync(s.Id, 0, default))!.Runs.Select(x => x.Outcome));
        await Finish(JobState.DeadLetter); Assert.Equal(1, await store.DispatchSchedulesAsync(Noon, default)); await Finish(); Assert.Equal(1, await store.DispatchSchedulesAsync(Noon, default)); await Finish();
        Assert.Equal(0, await store.DispatchSchedulesAsync(Noon, default));
        Assert.False((await store.BackgroundWorkAsync(Noon, default)).Schedules);
        Assert.Equal(["2026-12-10", "2026-12-13", "2026-12-14"], (await db.Jobs.AsNoTracking().ToListAsync()).Select(DayIn).Order());
        var details = (await service.GetAsync(s.Id, 0, default))!; Assert.Equal(0, details.DaysWaiting); Assert.Equal([15, 14, 11], details.Runs.Select(x => x.Day!.Value.Day)); Assert.Equal("DeadLetter", details.Runs[2].Outcome);
        Assert.All(await db.Jobs.AsNoTracking().ToListAsync(), x => Assert.Equal(s.Id, UsualRuns.ScheduleOf(x)));
    }

    [Fact] public async Task A_range_can_be_stopped_and_refuses_what_makes_no_sense()
    {
        var s = await AddSchedule(x => { x.Payload = Dated; x.Cron = "0 9 * * 1-5"; x.NextUtc = Noon.AddDays(1); }); var service = Schedules();
        async Task Refused(string text, DateOnly from, DateOnly to, bool every = false, Guid? id = null) => Assert.Contains(text, (await Assert.ThrowsAsync<ArgumentException>(() => service.RunRangeAsync(id ?? s.Id, from, to, every, Noon, default))).Message);
        await Refused("future", new(2026, 12, 1), new(2026, 12, 17)); await Refused("after", new(2026, 12, 2), new(2026, 12, 1)); await Refused("does not run", new(2026, 12, 12), new(2026, 12, 13)); await Refused("at most 100", new(2026, 1, 1), new(2026, 12, 1));
        var fixedDay = await AddSchedule(x => { x.Payload = """{"settings":{"Report:Day":"2026-12-01"}}"""; x.NextUtc = Noon.AddDays(1); }); await Refused("changes with the day", new(2026, 12, 1), new(2026, 12, 2), false, fixedDay.Id);
        Assert.Equal(ScheduleChange.NotFound, (await service.RunRangeAsync(Guid.NewGuid(), new(2026, 12, 1), new(2026, 12, 2), false, Noon, default)).Change);
        Assert.Equal((ScheduleChange.Done, 2), await service.RunRangeAsync(s.Id, new(2026, 12, 12), new(2026, 12, 13), true, Noon, default));
        await store.DispatchSchedulesAsync(Noon, default); await store.MaintainAsync(Noon.AddDays(90), 30, default);
        Assert.Equal(1, await service.StopRangeAsync(s.Id, default)); await Finish(); Assert.Equal(0, await store.DispatchSchedulesAsync(Noon, default));
        await service.RunRangeAsync(s.Id, new(2026, 12, 14), new(2026, 12, 15), false, Noon, default); Assert.True(await service.DeleteAsync(s.Id, default)); Assert.Equal(0, await store.DispatchSchedulesAsync(Noon, default));
    }

    [Theory] [InlineData(OverlapPolicies.Skip)] [InlineData(OverlapPolicies.Wait)] public async Task Days_that_run_again_never_overlap_with_the_timetable_nor_replace_it(string policy)
    {
        var s = await AddSchedule(x => { x.Payload = Dated; x.Cron = "0 9 * * *"; x.OverlapPolicy = policy; x.NextUtc = Noon.AddMinutes(10); });
        await Schedules().RunRangeAsync(s.Id, new(2026, 12, 13), new(2026, 12, 14), false, Noon, default); Assert.Equal(1, await store.DispatchSchedulesAsync(Noon, default));
        // The occurrence is due while the first day runs: it waits, then goes before the second day.
        Assert.Equal(0, await store.DispatchSchedulesAsync(Noon.AddMinutes(11), default)); await Finish();
        Assert.Equal(1, await store.DispatchSchedulesAsync(Noon.AddMinutes(12), default)); await using var db = factory.CreateDbContext();
        Assert.Equal("2026-12-15", DayIn(await db.Jobs.AsNoTracking().SingleAsync(x => x.State == JobState.Pending)));
        Assert.Equal(0, await store.DispatchSchedulesAsync(Noon.AddMinutes(13), default)); await Finish(); Assert.Equal(1, await store.DispatchSchedulesAsync(Noon.AddMinutes(14), default));
        Assert.Equal(0, await db.ScheduleRuns.CountAsync(x => x.Overlapped));
    }

    // ---- What changed ----------------------------------------------------------------------------------------------

    [Fact] public async Task A_failed_run_says_what_changed_since_the_last_success()
    {
        var measures = new RunMeasures(); var watched = new JobStore(factory, participants: [new UsualRunParticipant(measures), new RunChangesParticipant(measures)]);
        var s = await AddSchedule(x => { x.Payload = """{"settings":{"Report:Day":"{date:yesterday}","Branch":"1"}}"""; x.MaxAttempts = 1; x.NextUtc = now.AddDays(30); }); var service = Schedules(); var at = now;
        async Task<Guid> Run(string? error, Dictionary<string, string> facts)
        {
            at = at.AddDays(1); await service.RunNowAsync(s.Id, at, default); var job = (await Claim(at))!; measures.Begin(job);
            measures.Report(job, facts, ["secret/report-key"]); Assert.True(await watched.CompleteAsync(job, at.AddSeconds(5), error, default)); measures.End(job); return job.Id;
        }
        Dictionary<string, string> Facts(string version) => new() { ["main"] = "Daily.exe", ["file:Daily.exe"] = version, ["version:Daily.exe"] = version };
        var catalog = Connections(); Assert.Equal(ConnectionChange.Done, await catalog.SaveAsync("secret", "report-key", new(), Secret("value", "y"), 0, now, default));
        var explainer = new JobExplainer(factory, Options.Create(new RunnerOptions())); async Task<RunChanges?> Changes(Guid job) => (await explainer.ExplainAsync(job, at, default))!.Changes;
        Assert.Null(await Changes(await Run("broken", Facts("1.4")))); // Nothing to compare with yet.
        var good = await Run(null, Facts("1.4")); Assert.Null(await Changes(good)); var since = at.AddSeconds(5);
        var same = (await Changes(await Run("broken", Facts("1.4"))))!; Assert.Empty(same.Items); Assert.Equal((good, since), (same.SinceJobId, same.SinceUtc)); // The date itself is no change.
        await using (var db = factory.CreateDbContext()) await db.Schedules.ExecuteUpdateAsync(x => x.SetProperty(y => y.Payload, """{"settings":{"Report:Day":"{date:yesterday}","Branch":"2"}}"""));
        Assert.Equal(ConnectionChange.Done, await catalog.SaveAsync("secret", "report-key", new(), Secret("value", "z"), 1, now, default));
        var failed = await Run("broken", Facts("1.5")); string[] expected = ["Daily.exe changed (1.4 → 1.5)", "The stored value \"report-key\" was changed", "Parameter Branch changed"];
        Assert.Equal(expected, (await Changes(failed))!.Items); Assert.Equal(expected, (await service.GetAsync(s.Id, 0, default))!.Runs[0].Changes!.Items);
        await using var check = factory.CreateDbContext(); var alert = await check.Alerts.AsNoTracking().SingleAsync(x => x.JobId == failed);
        Assert.Contains(AlertRouteStore.Compose(alert, s, 0, null, await Changes(failed)).Facts, x => x.Item1 == "Changed since then" && x.Item2 == string.Join("; ", expected));
        await Run(null, Facts("1.5")); Assert.Empty((await Changes(await Run("broken", Facts("1.5"))))!.Items); Assert.Equal(1, await check.RunBaselines.CountAsync());
        await watched.MaintainAsync(at.AddDays(60), 30, default); Assert.Equal(0, await check.RunDifferences.CountAsync()); Assert.True(await service.DeleteAsync(s.Id, default)); Assert.Equal(0, await check.RunBaselines.CountAsync());
    }

    [Fact] public async Task First_successes_of_a_schedule_that_end_together_all_complete()
    {
        var measures = new RunMeasures(); var watched = new JobStore(factory, participants: [new RunChangesParticipant(measures)]); var s = await AddSchedule(x => x.NextUtc = now.AddDays(1));
        var jobs = new List<Job>(); for (var i = 0; i < 6; i++) { await Schedules().RunNowAsync(s.Id, now.AddSeconds(i), default); jobs.Add((await Claim(now.AddSeconds(i)))!); measures.Begin(jobs[i]); }
        Assert.All(await Task.WhenAll(jobs.Select(x => watched.CompleteAsync(x, now.AddSeconds(8), null, default))), Assert.True);
        await using var db = factory.CreateDbContext(); Assert.Equal((6, 1), (await db.Jobs.CountAsync(x => x.State == JobState.Succeeded), await db.RunBaselines.CountAsync()));
    }

    [Fact] public async Task An_application_reports_its_files_even_when_it_fails()
    {
        Runner.Contracts.JobContext Context(List<string> calls) => new(Guid.NewGuid(), "{}", 1) { WriteLogAsync = (_, _, _) => Task.CompletedTask, InvokeHostAsync = (name, json, _) => { lock (calls) calls.Add(name + json); return Task.FromResult("{}"); } };
        var options = new OperationOptions { Applications = { ["fails"] = new() { FileName = "/bin/false" }, ["gone"] = new() { FileName = "/missing/app" } } }; var commands = new ApplicationCommands(Options.Create(options));
        foreach (var name in new[] { "fails", "gone" })
        {
            var calls = new List<string>(); await Assert.ThrowsAsync<JobExecutionException>(() => commands.ExecuteAsync(new(name), Context(calls), default));
            var facts = Assert.Single(calls, x => x.StartsWith(RunFactsOperation.OperationName)); Assert.Equal(name == "fails", facts.Contains("file:false")); Assert.DoesNotContain("/missing", facts);
        }
    }

    [Fact] public async Task Run_days_upgrade_preserves_the_history_and_is_repeatable()
    {
        var s = await AddSchedule(x => { x.Payload = Dated; x.NextUtc = Noon; }); await store.DispatchSchedulesAsync(Noon, default); await using var db = factory.CreateDbContext();
        await UndoRunDaysAsync(db); await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        var run = await db.ScheduleRuns.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, false, null), (run.ScheduleId, run.Waiting, run.Day)); await Finish();
        Assert.Equal(ScheduleChange.Done, (await Schedules().RunRangeAsync(s.Id, new(2026, 12, 1), new(2026, 12, 2), false, Noon, default)).Change); Assert.Equal(1, await store.DispatchSchedulesAsync(Noon, default));
        db.RunBaselines.Add(new RunBaseline { ScheduleId = s.Id }); db.RunDifferences.Add(new RunDifference { JobId = s.Id }); await db.SaveChangesAsync();
    }
}
