using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

// Jobs that must not run together, and what is known about earlier failures.
public sealed partial class StoreTests
{
    private static readonly TimeSpan TestLease = TimeSpan.FromMinutes(1);
    private async Task<Job> AddLabelled(string? resource, int order, string? package = null)
    {
        await using var db = factory.CreateDbContext(); var at = now.AddMinutes(-60 + order);
        var job = new Job { Type = "test", Resource = resource, PackageId = package, PackageVersion = package is null ? null : "1.0.0", CreatedUtc = at, AvailableUtc = at, PriorityUtc = at }; db.Jobs.Add(job); await db.SaveChangesAsync(); return job;
    }

    [Fact] public async Task Jobs_with_the_same_label_run_one_after_the_other()
    {
        var first = await AddLabelled("Logo", 1); var second = await AddLabelled("Logo", 2); var other = await AddLabelled("logo", 3); var free = await AddLabelled(null, 4);
        var one = await store.ClaimAsync("a", now, TestLease, default); Assert.Equal(first.Id, one!.Id);
        Assert.Equal(other.Id, (await store.ClaimAsync("b", now, TestLease, default))!.Id); // Another label: names are compared exactly.
        Assert.Equal(free.Id, (await store.ClaimAsync("b", now, TestLease, default))!.Id); Assert.Null(await store.ClaimAsync("b", now, TestLease, default));
        var why = await new JobExplainer(factory, Microsoft.Extensions.Options.Options.Create(new RunnerOptions())).ExplainAsync(second.Id, now, default); Assert.Equal("resource_busy", why!.Code); Assert.Contains("Logo", why.Message);
        Assert.True(await store.RenewAsync(one, now, TimeSpan.FromMinutes(5), default)); Assert.Null(await store.ClaimAsync("b", now.AddMinutes(2), TimeSpan.FromSeconds(1), default) is { Resource: "Logo" } wrong ? wrong : null);
        Assert.True(await store.CompleteAsync(one, now.AddMinutes(2), null, default)); Assert.Equal(second.Id, (await ClaimLabel("Logo", now.AddMinutes(2)))!.Id);
    }
    private async Task<Job?> ClaimLabel(string label, DateTime at)
    { while (await store.ClaimAsync("c", at, TestLease, default) is { } job) if (job.Resource == label) return job; return null; }

    [Fact] public async Task A_job_whose_worker_is_gone_gives_its_label_back_and_is_recovered()
    {
        var gone = await AddLabelled("Logo", 1); await AddLabelled("Logo", 2); var lost = await store.ClaimAsync("a", now, TestLease, default); var later = now.AddMinutes(2);
        await using (var db = factory.CreateDbContext()) await db.Jobs.Where(x => x.Id == gone.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PriorityUtc, now.AddMinutes(-1))); // The other one is next.
        var next = await store.ClaimAsync("b", later, TestLease, default); Assert.NotNull(next); Assert.Null(await store.ClaimAsync("b", later, TestLease, default));
        Assert.NotEqual(gone.Id, next!.Id); Assert.False(await store.RenewAsync(lost!, now.AddSeconds(30), TestLease, default)); // A renewal that waited too long for the lock.
        Assert.False(await store.RenewAsync(lost!, later, TestLease, default)); Assert.False(await store.CompleteAsync(lost!, later, null, default));
    }

    [Fact] public async Task Many_workers_never_run_two_jobs_of_one_label()
    {
        for (var i = 0; i < 12; i++) await AddLabelled(i % 2 == 0 ? "Logo" : "Files", i);
        var done = 0; var running = new System.Collections.Concurrent.ConcurrentDictionary<string, Guid>();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async w =>
        {
            for (var tries = 0; tries < 300 && Volatile.Read(ref done) < 12; tries++)
            {
                if (await store.ClaimAsync("w" + w, now, TestLease, default) is not { } job) { await Task.Delay(10); continue; }
                Assert.True(running.TryAdd(job.Resource!, job.Id), "Two jobs with the label " + job.Resource); await Task.Delay(5); running.TryRemove(job.Resource!, out _);
                Assert.True(await store.CompleteAsync(job, now, null, default)); Interlocked.Increment(ref done);
            }
        }));
        Assert.Equal(12, done);
    }

    [Fact] public async Task A_waiting_label_does_not_hide_other_work()
    {
        for (var i = 0; i < 80; i++) await AddLabelled("Logo", i % 50); var free = await AddLabelled(null, 59);
        Assert.Equal("Logo", (await store.ClaimAsync("a", now, TestLease, default))!.Resource); Assert.Equal(free.Id, (await store.ClaimAsync("a", now, TestLease, default))!.Id);
    }

    [Fact] public async Task Jobs_of_a_schedule_get_its_label()
    {
        await AddSchedule(x => x.Resource = "Logo"); await store.DispatchSchedulesAsync(now, default); await using var db = factory.CreateDbContext(); Assert.Equal("Logo", (await db.Jobs.SingleAsync()).Resource);
        Assert.False(SharedResource.Valid(" x")); Assert.False(SharedResource.Valid("")); Assert.False(SharedResource.Valid(new string('x', 65))); Assert.True(SharedResource.Valid(null));
        await store.MaintainAsync(now.AddDays(1), 14, default); await store.ClaimAsync("a", now, TestLease, default); await store.MaintainAsync(now, 14, default); Assert.Equal("Logo", (await db.SharedResources.SingleAsync()).Name);
    }

    private async Task<Guid> FailRun(Guid schedule, DateTime at, string line, string code = "process_exit_1", int attempts = 1)
    {
        var failing = new JobStore(factory, participants: [new FailureParticipant()]); await using var db = factory.CreateDbContext();
        var job = new Job { Type = "test", IdempotencyKey = $"schedule:{schedule}:{at.Ticks}", CreatedUtc = at, AvailableUtc = at, PriorityUtc = at, MaxAttempts = attempts };
        db.Jobs.Add(job); db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = schedule, DueUtc = at, JobId = job.Id }); await db.SaveChangesAsync();
        for (var i = 1; i <= attempts; i++)
        {
            var claimed = await failing.ClaimAsync("a", at.AddHours(i), TestLease, default); Assert.Equal(job.Id, claimed!.Id);
            db.JobLogs.Add(new JobLog { JobId = job.Id, LeaseToken = claimed.LeaseToken!.Value, TimestampUtc = at, Level = "Error", Message = line }); await db.SaveChangesAsync();
            Assert.True(await failing.CompleteAsync(claimed, at.AddHours(i), i < attempts ? "earlier_code" : code, default));
        }
        return job.Id;
    }
    private async Task<FailureHistory?> History(Guid job, DateTime at) { await using var db = factory.CreateDbContext(); return await FailureHistoryStore.ReadAsync(db, job, at, default); }

    [Fact] public async Task The_same_failure_is_recognized_with_its_day_and_what_helped()
    {
        var s = await AddSchedule(x => { x.Name = "import"; x.Enabled = false; }); var start = now.AddDays(-28); var weekday = start.DayOfWeek.ToString();
        await using (var db = factory.CreateDbContext()) { db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = s.Id, DueUtc = start.AddDays(1), JobId = Guid.NewGuid() }); await db.SaveChangesAsync(); }
        var one = await FailRun(s.Id, start, "SqlException: Timeout after 30 s, id 17"); Assert.Equal((1, null), ((await History(one, start.AddHours(2)))!.Count, (await History(one, start.AddHours(2)))!.PreviousUtc));
        var notes = new FailureHistoryStore(factory); Assert.True(await notes.SolveAsync(one, "Restarted the backup server", "ayse", start.AddHours(3), default)); Assert.False(await notes.SolveAsync(Guid.NewGuid(), "x", "y", now, default));
        await FailRun(s.Id, start.AddDays(7), "SqlException: Timeout after 31 s, id 99", attempts: 2); var different = await FailRun(s.Id, start.AddDays(8), "FileNotFoundException: day.csv"); var last = await FailRun(s.Id, start.AddDays(14), "SqlException: Timeout after 5 s, id 3");
        var history = await History(last, start.AddDays(15)); Assert.Equal(3, history!.Count); Assert.Contains("always on " + weekday, history.Text); Assert.Equal(("Restarted the backup server", "ayse"), (history.Solution, history.SolvedBy));
        Assert.Null((await History(different, start.AddDays(15)))!.Solution); Assert.Equal(1, (await History(different, start.AddDays(15)))!.Count);
        await using var read = factory.CreateDbContext(); var alert = await read.Alerts.AsNoTracking().SingleAsync(x => x.JobId == last); var facts = AlertRouteStore.Compose(alert, s, 0, null, null, history).Facts;
        Assert.Contains(facts, x => x.Name == "Seen before" && x.Value.Contains("3 times")); Assert.Contains(facts, x => x.Name == "What helped" && x.Value.Contains("backup server")); Assert.DoesNotContain(facts, x => x.Value.Contains("SqlException"));
        await store.MaintainAsync(now.AddDays(ScheduleFailure.KeptDays + 1), 14, default); Assert.Empty(await read.ScheduleFailures.ToListAsync());
    }

    [Fact] public void A_day_in_common_counts_only_when_the_schedule_also_runs_on_others()
    {
        DateOnly[] mondays = [new(2026, 3, 2), new(2026, 3, 9), new(2026, 3, 16)], firsts = [new(2026, 3, 1), new(2026, 4, 1), new(2026, 5, 1)];
        Assert.Equal(", always on Monday", FailureHistoryStore.Pattern(mondays, [.. mondays, new(2026, 3, 3)])); Assert.Null(FailureHistoryStore.Pattern(mondays, mondays)); Assert.Null(FailureHistoryStore.Pattern(mondays[..2], [new(2026, 3, 3)]));
        Assert.Equal(", always on day 1 of the month", FailureHistoryStore.Pattern(firsts, [new(2026, 3, 2)])); Assert.Null(FailureHistoryStore.Pattern([mondays[0], mondays[0], mondays[0]], [new(2026, 3, 3)]));
    }

    [Fact] public async Task Failures_upgrade_keeps_jobs_and_schedules_and_is_repeatable()
    {
        var s = await AddSchedule(x => x.Name = "kept"); var job = await AddLabelled(null, 1); await using var db = factory.CreateDbContext();
        await UndoFailuresAsync(db); await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal("kept", (await db.Schedules.AsNoTracking().SingleAsync()).Name); Assert.Null((await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == job.Id)).Resource);
        await db.Jobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Resource, "Logo")); Assert.Equal("Logo", (await store.ClaimAsync("a", now, TestLease, default))!.Resource); await FailRun(s.Id, now.AddDays(-1), "x");
    }
}
