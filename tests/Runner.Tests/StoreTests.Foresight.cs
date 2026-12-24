using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

/// <summary>Warnings before a result is late, files that arrive together, trials of a new version and runs of the previous one.</summary>
public sealed partial class StoreTests
{
    /// <summary>Records runs that succeeded on the days before, each of the given length.</summary>
    private async Task Learn(Schedule schedule, int minutes, int runs = 5)
    {
        await using var db = factory.CreateDbContext();
        for (var i = 1; i <= runs; i++)
        {
            var at = now.AddDays(-i); var job = new Job { Type = schedule.Type, Payload = "{}", State = JobState.Succeeded, CreatedUtc = at, AvailableUtc = at, FinishedUtc = at.AddMinutes(minutes) };
            db.Jobs.Add(job); db.Attempts.Add(new ExecutionAttempt { Id = Guid.NewGuid(), JobId = job.Id, JobType = job.Type, Attempt = 1, StartedUtc = at, FinishedUtc = job.FinishedUtc, Outcome = "Succeeded" });
            db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = schedule.Id, DueUtc = at, JobId = job.Id });
        }
        await db.SaveChangesAsync();
    }
    private async Task Expect(Schedule schedule) { await using var db = factory.CreateDbContext(); await RunForecast.PlanAsync(db, schedule, now, default); }
    private async Task<ScheduleForecast> Forecast(Guid schedule) { await using var db = factory.CreateDbContext(); return await db.ScheduleForecasts.AsNoTracking().SingleAsync(x => x.ScheduleId == schedule); }
    private async Task<List<JobAlert>> Warnings() { await using var db = factory.CreateDbContext(); return await db.Alerts.AsNoTracking().Where(x => x.ErrorCode == RunForecast.Code).OrderBy(x => x.CreatedUtc).ToListAsync(); }
    /// <summary>Later today, as the time a schedule in UTC stores.</summary>
    private string Clock(int minutes) => now.AddMinutes(minutes).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    private DateTime Whole(int minutes) { var at = now.AddMinutes(minutes); return new(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, DateTimeKind.Utc); }

    [Fact] public async Task A_chain_that_will_not_be_ready_in_time_is_reported_once_before_it_is_late()
    {
        var report = await Target("Report", x => x.ReadyBy = Clock(40)); var load = await AddSchedule(x => { x.Name = "Load"; x.OnSuccessId = report.Id; x.NextUtc = now; x.IntervalSeconds = 86400; });
        await Learn(load, 20); await Learn(report, 10); await Expect(report); await store.DispatchSchedulesAsync(now, default);
        Assert.True((await store.BackgroundWorkAsync(now, default)).Forecasts); Assert.Equal(0, await Schedules().CheckForecastsAsync(now, default)); // 30 minutes are enough.
        Assert.Equal(now.AddMinutes(30), (await Forecast(report.Id)).ExpectedUtc); Assert.False((await store.BackgroundWorkAsync(now.AddSeconds(30), default)).Forecasts);

        // The first one has not started after 15 minutes: the time is over in 25, but 30 are needed.
        var raised = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Schedules().CheckForecastsAsync(now.AddMinutes(15), default))); Assert.Equal(1, raised.Sum());
        var warning = Assert.Single(await Warnings()); Assert.Equal(report.Id, warning.ScheduleId); Assert.Contains("\"Load\", \"Report\"", warning.Detail); Assert.Contains("30 min together", warning.Detail); Assert.Contains($"needed by {report.ReadyBy}", warning.Detail);
        Assert.Equal(0, await Schedules().CheckForecastsAsync(now.AddMinutes(17), default)); Assert.Single(await Warnings());
        var message = AlertRouteStore.Compose(warning, report, 0, null); Assert.Contains("Report", message.Title); Assert.Contains(message.Facts, x => x.Item2 == warning.Detail);

        // It is done in time after all, and nothing more is expected today.
        await End(now.AddMinutes(18), null); await store.DispatchSchedulesAsync(now.AddMinutes(19), default); await End(now.AddMinutes(20), null);
        await Schedules().CheckForecastsAsync(now.AddMinutes(21), default); Assert.Null((await Forecast(report.Id)).ExpectedUtc);
        Assert.True((await Forecast(report.Id)).CheckUtc > now.AddMinutes(30)); Assert.Equal(0, await Schedules().CheckForecastsAsync(now.AddMinutes(37), default)); Assert.Single(await Warnings());
    }

    [Fact] public async Task A_forecast_counts_a_running_job_and_maintenance_and_says_nothing_without_experience()
    {
        var s = await AddSchedule(x => { x.Name = "Load"; x.ReadyBy = Clock(30); x.NextUtc = now; x.IntervalSeconds = 86400; }); await Expect(s); await store.DispatchSchedulesAsync(now, default);
        await Learn(s, 20, RunForecast.Needed - 1); Assert.Equal(0, await Schedules().CheckForecastsAsync(now.AddMinutes(29), default)); Assert.Empty(await Warnings());
        await Learn(s, 20, 0); await using (var db = factory.CreateDbContext())
        {
            var at = now.AddDays(-9); var job = new Job { Type = s.Type, Payload = "{}", State = JobState.Succeeded, CreatedUtc = at, AvailableUtc = at, FinishedUtc = at.AddMinutes(20) };
            db.Jobs.Add(job); db.Attempts.Add(new ExecutionAttempt { Id = Guid.NewGuid(), JobId = job.Id, JobType = job.Type, Attempt = 1, StartedUtc = at }); db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = s.Id, DueUtc = at, JobId = job.Id }); await db.SaveChangesAsync();
        }
        await Expect(s); await Maintenance().AddAsync(now.AddMinutes(1), now.AddMinutes(6), null, now, default);
        Assert.Equal(0, await Schedules().CheckForecastsAsync(now.AddMinutes(2), default)); Assert.Equal(now.AddMinutes(26), (await Forecast(s.Id)).ExpectedUtc); // It can start when maintenance ends.
        await Claim(now.AddMinutes(8)); Assert.Equal(0, await Schedules().CheckForecastsAsync(now.AddMinutes(9), default)); Assert.Equal(now.AddMinutes(28), (await Forecast(s.Id)).ExpectedUtc);
        Assert.Equal(0, await Schedules().CheckForecastsAsync(now.AddMinutes(27), default)); Assert.Equal(1, await Schedules().CheckForecastsAsync(Whole(30).AddSeconds(-20), default)); // It takes longer than usual.
    }

    [Fact] public async Task A_short_job_that_never_started_is_reported_when_the_time_has_passed()
    {
        var s = await AddSchedule(x => { x.Name = "Load"; x.ReadyBy = Clock(30); x.NextUtc = now; x.IntervalSeconds = 86400; }); await Learn(s, 0); await Expect(s); await store.DispatchSchedulesAsync(now, default);
        Assert.Equal(0, await Schedules().CheckForecastsAsync(Whole(30).AddSeconds(-20), default)); Assert.Equal(Whole(30), (await Forecast(s.Id)).CheckUtc);
        Assert.Equal(1, await Schedules().CheckForecastsAsync(Whole(30).AddSeconds(5), default)); Assert.Single(await Warnings()); Assert.Equal(0, await Schedules().CheckForecastsAsync(Whole(33), default));
    }

    [Fact] public async Task A_failure_on_the_way_is_reported_for_the_schedule_that_waits_for_it()
    {
        var report = await Target("Report", x => x.ReadyBy = Clock(60)); var load = await AddSchedule(x => { x.Name = "Load"; x.OnSuccessId = report.Id; x.MaxAttempts = 1; x.NextUtc = now; x.IntervalSeconds = 86400; x.ReadyBy = Clock(60); });
        await Learn(load, 5); await Learn(report, 5); await Expect(report); await Expect(load); await store.DispatchSchedulesAsync(now, default); await End(now, "broken");
        Assert.Equal(1, await Schedules().CheckForecastsAsync(now.AddMinutes(1), default)); // Load itself has its own alert.
        var warning = Assert.Single(await Warnings()); Assert.Equal(report.Id, warning.ScheduleId); Assert.StartsWith("\"Load\" did not succeed", warning.Detail);
    }

    [Fact] public async Task The_time_a_result_is_needed_is_checked_and_kept_with_the_schedule()
    {
        var s = await AddSchedule(x => x.Name = "Load"); ScheduleEdit Edit(string? ready) => new("Load", s.Payload, null, null, 3600, null, "UTC", "Coalesce", null, ReadyBy: ready);
        foreach (var wrong in new[] { "25:00", "6:00", "soon" }) await Assert.ThrowsAsync<ArgumentException>(() => Schedules().UpdateAsync(s.Id, Edit(wrong), 0, now, default));
        Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(s.Id, Edit("06:00"), 0, now, default)); Assert.Equal(now, (await Forecast(s.Id)).CheckUtc);
        Assert.Equal("06:00", (await Schedules().GetAsync(s.Id, 0, default))!.Schedule.ReadyBy); await using var db = factory.CreateDbContext();
        Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(s.Id, Edit(null), (await db.Schedules.SingleAsync()).Revision, now, default)); Assert.False(await db.ScheduleForecasts.AnyAsync());
    }

    // ---- Files that belong together --------------------------------------------------------------------------------

    [Fact] public async Task Files_can_start_one_run_together_when_no_more_arrive()
    {
        using var folder = new Folder(); var files = Files(); var id = Guid.NewGuid(); var archive = await Target("archive", x => x.Payload = """{"n":"{file:names}"}""");
        var target = await Target("import", x => { x.Payload = """{"names":"{file:names}","paths":"{file:paths}","first":"{file:name}"}"""; x.OnSuccessId = archive.Id; });
        await files.SaveAsync(id, new(target.Id, folder.Path, "*.csv", Mode: FileModes.Together), 0, default); await Look(files, id, now);
        folder.Write("a.csv"); await Look(files, id, now.AddMinutes(1)); folder.Write("b.csv", "x", 1);
        Assert.Equal(0, await Look(files, id, now.AddMinutes(2))); // The first is complete, but another one has just arrived.
        Assert.Equal(1, (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Attempt(() => Look(Files(), id, now.AddMinutes(3)))))).Sum()); Assert.Equal(0, await Look(files, id, now.AddMinutes(4)));
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(4), default)); await using var db = factory.CreateDbContext(); var job = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Equal(JsonSerializer.Serialize(new { names = "a.csv;b.csv", paths = folder.Path + "/a.csv;" + folder.Path + "/b.csv", first = "a.csv" }), job.Payload);
        Assert.Equal("a.csv, b.csv", (await Schedules().GetAsync(target.Id, 0, default))!.Runs.Single().File);
        await End(now.AddMinutes(5), null); Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(6), default)); Assert.Equal("""{"n":"a.csv;b.csv"}""", (await db.Jobs.AsNoTracking().SingleAsync(x => x.State == JobState.Pending)).Payload); // The next schedule gets all of them.
    }

    [Fact] public async Task A_long_list_of_files_is_split_so_that_it_fits_into_a_parameter()
    {
        using var folder = new Folder(); var files = Files(); var id = Guid.NewGuid(); var target = await Target("import", x => x.Payload = """{"names":"{file:names}"}""");
        for (var i = 0; i < 50; i++) folder.Write($"{i:00}-{new string('x', 100)}.csv", "x", i);
        await files.SaveAsync(id, new(target.Id, folder.Path, IncludeExisting: true, Mode: FileModes.Together), 0, default); await Look(files, id, now); Assert.Equal(2, await Look(files, id, now.AddMinutes(1)));
        var names = (await RunsOf(target.Id)).Select(x => JsonSerializer.Deserialize<string[]>(x.InputFiles!)!).ToList(); Assert.Equal(50, names.SelectMany(x => x).Distinct().Count()); Assert.All(names, x => Assert.True(string.Join(';', x).Length <= 4000));
    }

    [Fact] public async Task A_set_of_files_starts_when_it_is_complete()
    {
        using var folder = new Folder(); var files = Files(); var id = Guid.NewGuid(); var target = await Target("import", x => x.Payload = """{"names":"{file:names}"}""");
        await Assert.ThrowsAsync<ArgumentException>(() => files.SaveAsync(id, new(target.Id, folder.Path, "*.csv", Mode: FileModes.Complete), 0, default)); await Assert.ThrowsAsync<ArgumentException>(() => files.SaveAsync(id, new(target.Id, folder.Path, Mode: "Other"), 0, default));
        await files.SaveAsync(id, new(target.Id, folder.Path, "*.csv;prices.csv;customers-*.xml", Mode: FileModes.Complete), 0, default); await Look(files, id, now);
        folder.Write("prices.csv"); folder.Write("orders-1.csv", "x", 1); await Look(files, id, now); foreach (var minute in new[] { 1, 60 }) Assert.Equal(0, await Look(files, id, now.AddMinutes(minute)));
        folder.Write("orders-2.csv", "x", 2); folder.Write("customers-1.xml", "x", 3); await Look(files, id, now.AddMinutes(61)); Assert.Equal(1, await Look(files, id, now.AddMinutes(62)));
        Assert.Equal("""["orders-1.csv","prices.csv","customers-1.xml"]""", (await RunsOf(target.Id)).Single().InputFiles);
        // The rest waits for the next set.
        folder.Write("customers-2.xml", "x", 4); await Look(files, id, now.AddMinutes(63)); Assert.Equal(0, await Look(files, id, now.AddMinutes(64))); folder.Write("prices.csv", "new", 5); await Look(files, id, now.AddMinutes(65)); Assert.Equal(1, await Look(files, id, now.AddMinutes(66)));
        Assert.Contains("orders-2.csv", (await RunsOf(target.Id))[1].InputFiles);
    }

    // ---- New and previous versions of an application ---------------------------------------------------------------

    [Fact] public async Task A_trial_starts_only_after_the_real_run_succeeded_and_is_removed_with_it()
    {
        await using var db = factory.CreateDbContext(); var trials = new ApplicationTrials(factory, null!); var request = new ProcessRequest("report", Settings: new() { ["Day"] = JsonSerializer.SerializeToElement("1") });
        var ids = new List<Guid>(); for (var i = 0; i < 2; i++) { db.Jobs.Add(new Job { Type = "runner.process", Payload = "{}", CreatedUtc = now.AddSeconds(i), AvailableUtc = now, MaxAttempts = 1 }); await db.SaveChangesAsync(); ids.Add((await db.Jobs.OrderByDescending(x => x.CreatedUtc).FirstAsync()).Id); }
        foreach (var id in ids) { Assert.True(await trials.PlanAsync(id, request, now, default)); Assert.False(await trials.PlanAsync(id, request, now, default)); }
        Assert.Equal(2, await db.Jobs.CountAsync(x => x.State == JobState.Blocked)); await new WorkflowService(factory).AdvanceAsync(now, default); Assert.Equal(2, await db.Jobs.CountAsync(x => x.State == JobState.Blocked));
        await End(now.AddMinutes(1), null); await End(now.AddMinutes(1), "broken"); await new WorkflowService(factory).AdvanceAsync(now.AddMinutes(2), default);
        var listed = await trials.ListAsync("report", default); Assert.Equal([JobState.Cancelled, JobState.Pending], listed.Select(x => x.State).Order().Reverse()); Assert.Empty(await trials.ListAsync("other", default));
        Assert.Contains("\"trialOf\"", (await db.Jobs.AsNoTracking().SingleAsync(x => x.State == JobState.Pending)).Payload); Assert.True(Admission.ReservedKey("trial:x"));
        await End(now.AddMinutes(3), null); await store.MaintainAsync(now.AddDays(400), 30, default); Assert.False(await db.JobDependencies.AnyAsync());
    }

    [Fact] public async Task A_failed_job_can_run_again_with_a_changed_payload()
    {
        await AddSchedule(x => { x.Payload = """{"application":"report"}"""; x.MaxAttempts = 1; }); await store.DispatchSchedulesAsync(now, default); await using var db = factory.CreateDbContext(); var id = (await db.Jobs.SingleAsync()).Id; var retry = new BulkRetryService(factory);
        Assert.False(await retry.RetryAsync(id, _ => "{}", now, default)); await End(now, "broken"); Assert.True(await retry.RetryAsync(id, x => x.Replace("report", "other"), now, default)); Assert.False(await retry.RetryAsync(id, null, now, default));
        var job = await db.Jobs.AsNoTracking().SingleAsync(); Assert.Equal((JobState.Pending, """{"application":"other"}""", 0), (job.State, job.Payload, job.Attempts)); Assert.NotNull(await Claim(now.AddMinutes(1)));
    }

    [Fact] public async Task A_run_that_used_the_previous_version_succeeds_with_an_alert()
    {
        var measures = new RunMeasures(); var runs = new ApplicationRuns(measures); var own = new JobStore(factory, participants: [runs]); var s = await AddSchedule(); await own.DispatchSchedulesAsync(now, default); var job = (await Claim(now))!;
        await Assert.ThrowsAsync<JobExecutionException>(() => runs.InvokeAsync(new HostCall(job), """{"detail":""}""", default)); await runs.InvokeAsync(new HostCall(job), """{"detail":"The new version 2 failed"}""", default);
        Assert.True(await own.CompleteAsync(job, now, null, default)); measures.End(job); Assert.False(runs.HasWork(job)); await using var db = factory.CreateDbContext(); var alert = await db.Alerts.SingleAsync();
        Assert.Equal((ApplicationRuns.PreviousCode, "The new version 2 failed", (Guid?)s.Id), (alert.ErrorCode, alert.Detail, alert.ScheduleId)); Assert.Equal(JobState.Succeeded, (await db.Jobs.SingleAsync()).State);
    }

    [Fact] public async Task Foresight_upgrade_keeps_schedules_folders_and_alerts_and_is_repeatable()
    {
        var s = await AddSchedule(x => x.Name = "kept"); await store.DispatchSchedulesAsync(now, default); await Alert(now); await using var db = factory.CreateDbContext(); using var folder = new Folder(); var id = Guid.NewGuid();
        await Files().SaveAsync(id, new(s.Id, folder.Path), 0, default); await UndoForesightAsync(db); await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal((s.Id, null), ((await db.Schedules.AsNoTracking().SingleAsync()).Id, (await db.Schedules.AsNoTracking().SingleAsync()).ReadyBy)); Assert.Equal(FileModes.Each, (await db.FileTriggers.AsNoTracking().SingleAsync()).Mode); Assert.Null((await db.Alerts.AsNoTracking().SingleAsync()).Detail);
        await Look(Files(), id, now); folder.Write("a"); await Look(Files(), id, now); Assert.Equal(1, await Look(Files(), id, now.AddMinutes(1))); s.ReadyBy = "06:00"; await db.Schedules.ExecuteUpdateAsync(x => x.SetProperty(y => y.ReadyBy, "06:00")); await Expect(s); await Schedules().CheckForecastsAsync(now, default); Assert.NotNull(await Forecast(s.Id));
    }
}
