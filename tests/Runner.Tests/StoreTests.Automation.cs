using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

/// <summary>Follow-up schedules, files that start a schedule, maintenance and the daily summary.</summary>
public sealed partial class StoreTests
{
    private const string FilePayload = """{"settings":{"Input":"{file:path}","Name":"{file:name}/{file:stem}"}}""";
    private MaintenanceService Maintenance() => new(factory);
    private FileTriggerService Files(params string[] folders) => new(factory, Options.Create(new OperationOptions { FileFolders = folders }), NullLogger<FileTriggerService>.Instance);
    private Task<Schedule> Target(string name, Action<Schedule>? configure = null) => AddSchedule(x => { x.Name = name; x.Enabled = false; configure?.Invoke(x); });
    private async Task<List<ScheduleRun>> RunsOf(Guid schedule) { await using var db = factory.CreateDbContext(); return await db.ScheduleRuns.AsNoTracking().Where(x => x.ScheduleId == schedule).OrderBy(x => x.DueUtc).ToListAsync(); }
    private async Task End(DateTime at, string? error, int attempts = 1)
    { for (var i = 0; i < attempts; i++) { var job = await Claim(at.AddMinutes(i * 10)); Assert.NotNull(job); Assert.True(await store.CompleteAsync(job, at.AddMinutes(i * 10), error, default)); } }

    // ---- Follow-ups ------------------------------------------------------------------------------------------------

    [Fact] public async Task An_ended_run_starts_the_schedule_chosen_for_its_result_exactly_once()
    {
        var good = await Target("good"); var bad = await Target("bad");
        var first = await AddSchedule(x => { x.Name = "first"; x.OnSuccessId = good.Id; x.OnFailureId = bad.Id; x.MaxAttempts = 2; });
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default)); Assert.False((await store.BackgroundWorkAsync(now.AddSeconds(1), default)).Schedules);
        await End(now, null); Assert.True((await store.BackgroundWorkAsync(now.AddSeconds(1), default)).Schedules);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.DispatchSchedulesAsync(now.AddSeconds(5), default))); await store.DispatchSchedulesAsync(now.AddSeconds(10), default);
        var run = Assert.Single(await RunsOf(good.Id)); Assert.Equal((RunCauses.After, first.Id, false), (run.Cause, run.CauseId, run.Waiting)); Assert.NotNull(run.JobId);
        Assert.Equal("first", (await Schedules().GetAsync(good.Id, 0, default))!.Runs.Single().After); Assert.False((await store.BackgroundWorkAsync(now.AddSeconds(11), default)).Schedules);
        await End(now.AddSeconds(20), null);

        // A failure counts only when no attempt is left. A run started by hand is followed as well.
        Assert.Equal(ScheduleChange.Done, (await Schedules().RunNowAsync(first.Id, now.AddMinutes(1), default)).Change);
        await End(now.AddMinutes(1), "broken"); Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(2), default)); await End(now.AddMinutes(12), "broken");
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(13), default)); Assert.Single(await RunsOf(bad.Id)); Assert.Single(await RunsOf(good.Id)); await End(now.AddMinutes(14), null);

        // The failed job succeeds when somebody tries it again: that is followed by the other schedule.
        await using (var db = factory.CreateDbContext()) Assert.Equal(1, await db.Jobs.CountAsync(x => x.State == JobState.DeadLetter));
        Assert.Equal(1, (await new BulkRetryService(factory).RetryAsync(new JobFilter { State = JobState.DeadLetter }, now.AddMinutes(15), default)).Processed);
        await End(now.AddMinutes(16), null); Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(17), default)); Assert.Equal(2, (await RunsOf(good.Id)).Count);
    }

    [Fact] public async Task A_lost_worker_is_a_failure_and_a_cancelled_run_starts_nothing()
    {
        var bad = await Target("bad"); var first = await AddSchedule(x => { x.OnFailureId = bad.Id; x.MaxAttempts = 1; x.NextUtc = now.AddDays(1); });
        await Schedules().RunNowAsync(first.Id, now, default); await Claim(); await store.RecoverAsync(now.AddMinutes(2), default);
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(2), default)); await End(now.AddMinutes(2), null);
        await Schedules().RunNowAsync(first.Id, now.AddMinutes(3), default); await using var db = factory.CreateDbContext(); await db.Jobs.Where(x => x.State == JobState.Pending).ExecuteUpdateAsync(s => s.SetProperty(x => x.CancellationRequested, true));
        await store.RecoverAsync(now.AddMinutes(4), default); Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(4), default)); Assert.Single(await RunsOf(bad.Id)); Assert.False(await db.ScheduleRuns.AnyAsync(x => x.Follow));
    }

    [Fact] public async Task Follow_ups_respect_the_overlap_choice_of_their_schedule()
    {
        foreach (var (policy, expected) in new[] { (OverlapPolicies.Allow, (3, 0, 0)), (OverlapPolicies.Skip, (1, 0, 2)), (OverlapPolicies.Wait, (1, 1, 1)) })
        {
            var target = await Target(policy, x => { x.OverlapPolicy = policy; x.Type = "slow"; }); var first = await AddSchedule(x => { x.OnSuccessId = target.Id; x.NextUtc = now.AddDays(1); });
            for (var i = 0; i < 3; i++)
            {
                var job = (await Schedules().RunNowAsync(first.Id, now.AddMinutes(i), default)).JobId; await using (var db = factory.CreateDbContext()) await db.Jobs.Where(x => x.Id == job).ExecuteUpdateAsync(s => s.SetProperty(x => x.State, JobState.Succeeded).SetProperty(x => x.FinishedUtc, now.AddMinutes(i)));
                await store.DispatchSchedulesAsync(now.AddMinutes(i).AddSeconds(5), default);
            }
            var runs = await RunsOf(target.Id); Assert.Equal(expected, (runs.Count(x => x.JobId != null), runs.Count(x => x.Waiting), runs.Count(x => x.Overlapped)));
        }
    }

    [Fact] public async Task Follow_ups_keep_the_day_of_the_run_before_and_cannot_form_a_circle()
    {
        var target = await Target("report", x => { x.TimeZoneId = "Europe/Istanbul"; x.Payload = """{"day":"{date:today}"}"""; });
        var late = new DateTime(2026, 12, 23, 20, 50, 0, DateTimeKind.Utc); // 23:50 in Istanbul
        var first = await AddSchedule(x => { x.TimeZoneId = "Europe/Istanbul"; x.Cron = "50 23 * * *"; x.NextUtc = late; x.OnSuccessId = target.Id; });
        await store.DispatchSchedulesAsync(late, default); await End(late.AddMinutes(20), null); await store.DispatchSchedulesAsync(late.AddMinutes(20), default);
        await using var db = factory.CreateDbContext(); Assert.Equal("""{"day":"2026-12-23"}""", (await db.Jobs.SingleAsync(x => x.State == JobState.Pending)).Payload);

        ScheduleEdit Edit(Guid? next) => new("report", target.Payload, null, null, 3600, null, "UTC", "Coalesce", null, OnSuccessId: next);
        Assert.Contains("circle", (await Assert.ThrowsAsync<ArgumentException>(() => Schedules().UpdateAsync(target.Id, Edit(first.Id), 0, now, default))).Message);
        Assert.Contains("circle", (await Assert.ThrowsAsync<ArgumentException>(() => Schedules().UpdateAsync(target.Id, Edit(target.Id), 0, now, default))).Message);
        Assert.Contains("not found", (await Assert.ThrowsAsync<ArgumentException>(() => Schedules().UpdateAsync(target.Id, Edit(Guid.NewGuid()), 0, now, default))).Message);
        var last = await Target("last"); Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(target.Id, Edit(last.Id), 0, now, default));
        Assert.Contains("report", await Schedules().LinkedAsync(last.Id, default)); Assert.Null(await Schedules().LinkedAsync(first.Id, default));
        await Schedules().DeleteAsync(last.Id, default); Assert.Null((await db.Schedules.AsNoTracking().SingleAsync(x => x.Id == target.Id)).OnSuccessId);
    }

    // ---- Files -----------------------------------------------------------------------------------------------------

    private sealed class Folder : IDisposable
    {
        public readonly string Path = Directory.CreateTempSubdirectory("runner-files-").FullName;
        public string Write(string name, string text = "x", int age = 0) { var file = System.IO.Path.Combine(Path, name); File.WriteAllText(file, text); File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(age)); return file; }
        public void Dispose() => Directory.Delete(Path, true);
    }
    /// <summary>Competing nodes may collide in the database; the next look repeats what one of them did not finish.</summary>
    private static async Task<int> Attempt(Func<Task<int>> look) { try { return await look(); } catch (Exception e) when (e is DbUpdateException or System.Data.Common.DbException or InvalidOperationException) { return 0; } }
    private async Task<int> Look(FileTriggerService files, Guid id, DateTime at)
    { await using var db = factory.CreateDbContext(); return await files.ScanAsync(await db.FileTriggers.AsNoTracking().SingleAsync(x => x.Id == id), at, default); }

    [Fact] public async Task A_file_starts_one_run_when_it_is_complete()
    {
        using var folder = new Folder(); var files = Files(); var id = Guid.NewGuid(); folder.Write("old.csv");
        var target = await Target("import", x => { x.Payload = FilePayload; x.DeadlineSeconds = 600; });
        Assert.Equal(ConnectionChange.Done, await files.SaveAsync(id, new(target.Id, folder.Path, "*.csv;*.txt"), 0, default)); Assert.True((await store.BackgroundWorkAsync(now, default)).Files);
        Assert.Equal(0, await Look(files, id, now)); Assert.Equal(0, await Look(files, id, now.AddMinutes(5))); // What was there before is left alone.
        var path = folder.Write("orders.csv", "a"); folder.Write("orders.pdf"); folder.Write("big.csv.part"); folder.Write("half.tmp");
        Assert.Equal(0, await Look(files, id, now.AddMinutes(6))); folder.Write("orders.csv", "ab", 1); // It still grows.
        Assert.Equal(0, await Look(files, id, now.AddMinutes(7))); Assert.Equal(0, await Look(files, id, now.AddMinutes(7).AddSeconds(5)));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Equal(0, await Look(files, id, now.AddMinutes(8))); // Somebody still writes.
        Assert.Equal(1, (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Attempt(() => Look(Files(), id, now.AddMinutes(9)))))).Sum());
        foreach (var minute in new[] { 10, 20 }) Assert.Equal(0, await Look(files, id, now.AddMinutes(minute)));
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(21), default)); Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(22), default));
        await using var db = factory.CreateDbContext(); var job = await db.Jobs.AsNoTracking().SingleAsync(); var settings = System.Text.Json.JsonDocument.Parse(job.Payload).RootElement.GetProperty("settings");
        Assert.Equal((path, "orders.csv/orders"), (settings.GetProperty("Input").GetString(), settings.GetProperty("Name").GetString()));
        var run = (await Schedules().GetAsync(target.Id, 0, default))!.Runs.Single(); Assert.Equal((RunCauses.File, "orders.csv", now.AddMinutes(31)), (run.Cause, run.File, run.DeadlineUtc));

        // The same name with new contents is a new file; a file that comes back unchanged is not.
        File.Delete(path); Assert.Equal(0, await Look(files, id, now.AddMinutes(30))); folder.Write("orders.csv", "ab", 1); foreach (var minute in new[] { 31, 32 }) Assert.Equal(0, await Look(files, id, now.AddMinutes(minute)));
        folder.Write("orders.csv", "next", 2); Assert.Equal(0, await Look(files, id, now.AddMinutes(33))); Assert.Equal(1, await Look(files, id, now.AddMinutes(34)));

    }

    [Fact] public async Task Files_run_one_after_the_other_in_their_order_unless_runs_may_overlap()
    {
        using var folder = new Folder(); for (var i = 0; i < 3; i++) folder.Write($"{3 - i}.csv", "x", i); var files = Files();
        foreach (var (policy, together) in new[] { (OverlapPolicies.Skip, 1), (OverlapPolicies.Allow, 3) })
        {
            var target = await Target(policy, x => { x.Payload = FilePayload; x.OverlapPolicy = policy; }); var id = Guid.NewGuid(); await files.SaveAsync(id, new(target.Id, folder.Path, IncludeExisting: true), 0, default);
            await Look(files, id, now); Assert.Equal(3, await Look(files, id, now.AddMinutes(1))); Assert.Equal(["3.csv", "2.csv", "1.csv"], (await RunsOf(target.Id)).Select(x => Path.GetFileName(x.InputFile!)));
            Assert.Equal(together, await store.DispatchSchedulesAsync(now.AddMinutes(2), default)); if (together > 1) continue;
            for (var i = 0; i < 3; i++) { Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(3 + i), default)); await End(now.AddMinutes(3 + i), null); Assert.Equal(i < 2 ? 1 : 0, await store.DispatchSchedulesAsync(now.AddMinutes(3 + i), default)); }
        }
    }

    [Fact] public async Task Folder_triggers_are_checked_and_report_problems()
    {
        using var folder = new Folder(); var target = await Target("import", x => x.Payload = FilePayload); var id = Guid.NewGuid(); var files = Files(folder.Path);
        foreach (var (definition, message) in new[] { (new FileTriggerDefinition(target.Id, "relative"), "full path"), (new(target.Id, Path.GetTempPath()), "not allowed"), (new(target.Id, folder.Path + "/missing"), "not found"),
            (new(target.Id, folder.Path, "a/*.csv"), "without a folder"), (new(target.Id, folder.Path, "*", 0), "waiting time"), (new(Guid.NewGuid(), folder.Path), "schedule to start") })
            Assert.Contains(message, (await Assert.ThrowsAsync<ArgumentException>(() => files.SaveAsync(id, definition, 0, default))).Message);
        Assert.False(Files(folder.Path).Permitted(folder.Path + "-other")); Assert.False(new FileTriggerService(factory, Options.Create(new OperationOptions { ApplicationFolders = ["/programs"] }), NullLogger<FileTriggerService>.Instance).Permitted(folder.Path));
        var inner = Directory.CreateDirectory(Path.Combine(folder.Path, "in")).FullName; await files.SaveAsync(id, new(target.Id, inner), 0, default); Assert.Equal(ConnectionChange.Conflict, await files.SaveAsync(id, new(target.Id, inner), 0, default));
        await Look(files, id, now); Directory.Delete(inner); await Look(files, id, now.AddMinutes(1)); Assert.Contains("cannot read the folder", (await files.ListAsync(default)).Single().Problem);
        Directory.CreateDirectory(inner); await Look(files, id, now.AddMinutes(2)); Assert.Null((await files.ListAsync(default)).Single().Problem);
        await Look(Files("/elsewhere"), id, now.AddMinutes(3)); Assert.Contains("not allowed", (await files.ListAsync(default)).Single().Problem); // Also when it was saved before the limit.

        // Switched off and on again: what arrived in between is only noted.
        await files.SaveAsync(id, new(target.Id, inner, Enabled: false), 1, default); File.WriteAllText(Path.Combine(inner, "between.csv"), "x"); await files.SaveAsync(id, new(target.Id, inner), 2, default);
        for (var i = 4; i < 7; i++) Assert.Equal(0, await Look(files, id, now.AddMinutes(i)));

        // A schedule that needs a file has no timetable, is not started by hand and is not deleted under its trigger.
        await Assert.ThrowsAsync<ArgumentException>(() => Schedules().SetEnabledAsync(target.Id, true, now, default)); Assert.Equal(ScheduleChange.NeedsFile, (await Schedules().RunNowAsync(target.Id, now, default)).Change);
        Assert.Contains("Files that arrive", await Schedules().LinkedAsync(target.Id, default)); Assert.True(await files.DeleteAsync(id, default)); Assert.Null(await Schedules().LinkedAsync(target.Id, default));
        await using var db = factory.CreateDbContext(); Assert.Equal(0, await db.FileArrivals.CountAsync());
    }

    [Fact] public async Task A_follow_up_receives_the_file_of_the_run_before()
    {
        using var folder = new Folder(); var files = Files(); var id = Guid.NewGuid(); var archive = await Target("archive", x => x.Payload = FilePayload); var target = await Target("import", x => x.OnSuccessId = archive.Id);
        await files.SaveAsync(id, new(target.Id, folder.Path), 0, default); await Look(files, id, now); var path = folder.Write("a.csv"); await Look(files, id, now); Assert.Equal(1, await Look(files, id, now.AddMinutes(1)));
        await store.DispatchSchedulesAsync(now.AddMinutes(1), default); await End(now.AddMinutes(1), null); Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddMinutes(2), default));
        await using var db = factory.CreateDbContext(); Assert.Contains(path, (await db.Jobs.SingleAsync(x => x.State == JobState.Pending)).Payload); await End(now.AddMinutes(2), null);
        // Without a file there is nothing it could work on.
        await Schedules().RunNowAsync(target.Id, now.AddMinutes(3), default); await End(now.AddMinutes(3), null); Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(4), default));
        Assert.Equal("NotStarted", (await Schedules().GetAsync(archive.Id, 0, default))!.Runs[0].Outcome);
    }

    // ---- Maintenance -----------------------------------------------------------------------------------------------

    [Fact] public async Task Nothing_starts_during_maintenance_and_afterwards_the_missed_run_policy_decides()
    {
        var hours = new Dictionary<string, int> { ["Coalesce"] = 1, ["Skip"] = 0, ["CatchUp"] = 3 }; var ids = new Dictionary<string, Guid>();
        foreach (var policy in hours.Keys) ids[policy] = (await AddSchedule(x => { x.MisfirePolicy = policy; x.NextUtc = now.AddMinutes(30); x.DeadlineSeconds = 600; })).Id;
        var window = await Maintenance().AddAsync(now, now.AddHours(3), "patches", now, default); var waiting = await Add();
        Assert.Null(await Claim(now.AddMinutes(1))); Assert.Equal("maintenance", (await new JobExplainer(factory, Options.Create(new RunnerOptions())).ExplainAsync(waiting.Id, now.AddMinutes(1), default))!.Code);
        foreach (var minute in new[] { 35, 95, 155 }) { Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(minute), default)); Assert.Equal(0, await Schedules().CheckDeadlinesAsync(now.AddMinutes(minute), default)); }
        var end = now.AddHours(3); for (var i = 0; i < 4; i++) await store.DispatchSchedulesAsync(end.AddSeconds(i), default);
        foreach (var (policy, count) in hours) Assert.Equal(count, (await RunsOf(ids[policy])).Count(x => x.JobId != null));
        // The deadline goes on where maintenance ended; it is not lost.
        Assert.Equal(0, await Schedules().CheckDeadlinesAsync(end.AddMinutes(9), default)); Assert.True(await Schedules().CheckDeadlinesAsync(end.AddMinutes(11), default) > 0); Assert.NotNull(await Claim(end));
    }

    [Fact] public async Task Maintenance_before_the_start_of_a_waiting_run_does_not_move_its_deadline()
    {
        var target = await Target("next", x => x.DeadlineSeconds = 600); var first = await AddSchedule(x => { x.OnSuccessId = target.Id; x.NextUtc = now.AddDays(1); });
        await using (var db = factory.CreateDbContext()) { db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = target.Id, DueUtc = now, Manual = true, Waiting = true, Cause = RunCauses.After, CauseId = first.Id, Day = new(2026, 12, 24) }); await db.SaveChangesAsync(); }
        await Maintenance().AddAsync(now.AddMinutes(1), now.AddHours(2), null, now, default); Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddHours(3), default));
        Assert.Equal(0, await Schedules().CheckDeadlinesAsync(now.AddHours(3).AddMinutes(9), default)); Assert.Equal(1, await Schedules().CheckDeadlinesAsync(now.AddHours(3).AddMinutes(11), default));
    }

    [Fact] public async Task Maintenance_can_be_planned_ended_and_removed()
    {
        var service = Maintenance(); foreach (var (from, to) in new[] { (1, 1), (-3, -1), (0, 24 * 32) }) await Assert.ThrowsAsync<ArgumentException>(() => service.AddAsync(now.AddHours(from), now.AddHours(to), null, now, default));
        var later = await service.AddAsync(now.AddHours(5), now.AddHours(6), null, now, default); var current = await service.AddAsync(now.AddHours(-1), now.AddHours(1), null, now, default); await Add();
        Assert.Equal([current.Id, later.Id], (await service.ListAsync(now, default)).Select(x => x.Id)); Assert.Null(await Claim());
        Assert.True(await service.EndAsync(current.Id, now, default)); Assert.False(await service.EndAsync(current.Id, now, default)); Assert.NotNull(await Claim());
        Assert.True(await service.EndAsync(later.Id, now, default)); await using var db = factory.CreateDbContext(); Assert.Equal(now, (await db.MaintenanceWindows.AsNoTracking().SingleAsync()).ToUtc);
        await store.MaintainAsync(now.AddDays(60), 30, default); Assert.Equal(0, await db.MaintenanceWindows.CountAsync());
    }

    [Fact] public void Deadlines_do_not_count_maintenance()
    {
        MaintenanceWindow W(int from, int to) => new() { FromUtc = now.AddMinutes(from), ToUtc = now.AddMinutes(to) }; int Until(params MaintenanceWindow[] windows) => (int)(MaintenanceService.Extend(now, now.AddMinutes(10), windows) - now).TotalMinutes;
        Assert.Equal((10, 10, 10, 15, 35, 45), (Until(), Until(W(-9, 0)), Until(W(10, 20)), Until(W(-5, 5)), Until(W(0, 20), W(5, 25)), Until(W(5, 20), W(22, 42))));
    }

    // ---- Daily summary ---------------------------------------------------------------------------------------------

    [Fact] public async Task The_daily_summary_is_sent_once_a_day_with_what_happened_and_what_comes()
    {
        var morning = new DateTime(2026, 12, 24, 4, 0, 0, DateTimeKind.Utc); var before = morning.AddHours(-12); // 07:00 in Istanbul
        var nightly = await AddSchedule(x => { x.Name = "Nightly"; x.Cron = "0 9 * * *"; x.TimeZoneId = "Europe/Istanbul"; x.NextUtc = morning.AddHours(2); }); var often = await AddSchedule(x => { x.Name = "Often"; x.IntervalSeconds = 3600; x.NextUtc = morning.AddHours(1); });
        await using var db = factory.CreateDbContext();
        void Ran(Schedule? s, JobState state, DateTime at, string? error = null) { var job = new Job { Type = "test", State = state, FinishedUtc = at, ErrorCode = error }; db.Jobs.Add(job); if (s is not null) db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = s.Id, DueUtc = at, JobId = job.Id, Missed = state == JobState.DeadLetter }); }
        for (var i = 0; i < 3; i++) Ran(often, JobState.Succeeded, before.AddMinutes(i)); Ran(nightly, JobState.DeadLetter, before, "process_exit_3"); Ran(null, JobState.DeadLetter, before.AddMinutes(1), "broken"); Ran(null, JobState.DeadLetter, before.AddMinutes(2), "broken");
        Ran(nightly, JobState.DeadLetter, morning.AddHours(-3), "today_already"); Ran(nightly, JobState.DeadLetter, morning.AddDays(-2), "too_old");
        db.RunMeasurements.Add(new RunMeasurement { JobId = Guid.NewGuid(), ScheduleId = often.Id, FinishedUtc = before, MeasuresJson = "{}", UnusualJson = """["It took 3 times longer"]""" }); await db.SaveChangesAsync();
        await Maintenance().AddAsync(morning.AddHours(15), morning.AddHours(19), null, morning, default);

        var routes = Routes(); var id = Guid.NewGuid(); var definition = Mail with { Failed = false, Missed = false, Unusual = false, Summary = "07:00", TimeZoneId = "Europe/Istanbul" };
        await Assert.ThrowsAsync<ArgumentException>(() => routes.SaveAsync(id, "Boss", definition with { Summary = "25:00" }, null, true, 0, before, default)); await Assert.ThrowsAsync<ArgumentException>(() => routes.SaveAsync(id, "Boss", definition with { TimeZoneId = null }, null, true, 0, before, default));
        await routes.SaveAsync(id, "Boss", definition, null, true, 0, before, default); await routes.RouteAsync(morning.AddSeconds(-1), default); Assert.Null(await routes.ClaimAsync(morning, default));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Routes().RouteAsync(morning.AddSeconds(1), default)));
        var (delivery, _, message) = (await routes.ClaimAsync(morning.AddSeconds(2), default))!.Value; Assert.Equal("Daily summary: 3 of 6 runs failed yesterday", message.Title); var facts = message.Facts.ToDictionary(x => x.Name, x => x.Value);
        Assert.Equal("6 runs: 3 succeeded, 3 failed", facts["Yesterday"]); Assert.Equal("Nightly (process_exit_3); test (broken) 2 times", facts["Failed"]); Assert.Equal("Nightly", facts["Missed the deadline"]); Assert.Equal("Often: It took 3 times longer", facts["Unusual"]);
        Assert.Equal("08:00 Often (16 times); 09:00 Nightly", facts["Today"]); Assert.Equal("Nothing starts from 2026-12-24 22:00 to 2026-12-25 02:00", facts["Maintenance"]);
        Assert.Null(await routes.ClaimAsync(morning.AddSeconds(3), default)); Assert.True(await routes.FinishAsync(delivery, "no answer", false, morning.AddSeconds(4), default)); // It is tried again, for the same day.
        var again = (await routes.ClaimAsync(morning.AddMinutes(1), default))!.Value; Assert.Equal(message.Title, again.Message.Title); Assert.True(await routes.FinishAsync(again.Delivery, null, false, morning.AddMinutes(1), default));

        // Three days without Runner lead to one message, and a recipient that is switched off gets none.
        await routes.RouteAsync(morning.AddDays(3).AddHours(2), default); Assert.Equal(2, await db.AlertDeliveries.CountAsync()); Assert.Equal(morning.AddDays(4), (await db.AlertRoutes.AsNoTracking().SingleAsync()).NextSummaryUtc);
        await routes.SaveAsync(id, "Boss", definition with { Schedules = [often.Id] }, null, true, 1, morning, default); Assert.Equal("Daily summary: all 3 runs of yesterday ended without a failure", (await routes.SummaryAsync((await routes.FindAsync(id, default))!, morning, default)).Title);
        await routes.SaveAsync(id, "Boss", definition, null, false, 2, morning, default); Assert.Null((await db.AlertRoutes.AsNoTracking().SingleAsync()).NextSummaryUtc);
    }

    // ---- Upgrade ---------------------------------------------------------------------------------------------------

    [Fact] public async Task Automation_upgrade_preserves_schedules_runs_and_recipients_and_is_repeatable()
    {
        var s = await AddSchedule(x => x.Name = "kept"); await store.DispatchSchedulesAsync(now, default); await Routes().SaveAsync(Guid.NewGuid(), "All", Mail, null, true, 0, now, default); await using var db = factory.CreateDbContext();
        await UndoAutomationAsync(db); await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        var read = await db.Schedules.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, "kept", false), (read.Id, read.Name, read.HasFollowUp)); var run = await db.ScheduleRuns.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, null, false), (run.ScheduleId, run.Cause, run.Follow));
        Assert.Null((await db.AlertRoutes.AsNoTracking().SingleAsync()).NextSummaryUtc); Assert.NotNull(await Claim());
        using var folder = new Folder(); var id = Guid.NewGuid(); await Files().SaveAsync(id, new(s.Id, folder.Path), 0, default); folder.Write("a"); await Look(Files(), id, now); Assert.Equal(1, await db.FileArrivals.CountAsync());
        await Maintenance().AddAsync(now, now.AddHours(1), "x", now, default); Assert.Null(await Claim(now.AddMinutes(1))); db.FileArrivals.Add(new FileArrival { TriggerId = id, Name = "a" }); await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
