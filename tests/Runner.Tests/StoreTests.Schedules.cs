using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private ScheduleService Schedules() => new(factory);
    private async Task<Schedule> AddSchedule(Action<Schedule>? configure = null)
    {
        await using var db = factory.CreateDbContext();
        var schedule = new Schedule { Type = "test", IntervalSeconds = 3600, NextUtc = now };
        configure?.Invoke(schedule); db.Schedules.Add(schedule); await db.SaveChangesAsync(); return schedule;
    }
    private static ScheduleEdit Edit(Schedule s) => new(s.Name, s.Payload, s.PackageId, s.PackageVersion, s.IntervalSeconds, s.Cron, s.TimeZoneId, s.MisfirePolicy, s.DeadlineSeconds);

    [Fact] public async Task Schedule_edit_keeps_the_calendar_unless_timing_changes_and_rejects_a_stale_revision()
    {
        var s = await AddSchedule(x => x.NextUtc = now.AddMinutes(7)); var service = Schedules();
        Assert.Equal(ScheduleChange.Done, await service.UpdateAsync(s.Id, Edit(s) with { Name = "nightly", Payload = """{"a":1}""" }, 0, now, default));
        var read = (await service.GetAsync(s.Id, 0, default))!.Schedule;
        Assert.Equal(("nightly", 1, now.AddMinutes(7)), (read.Name, read.Revision, read.NextUtc));
        Assert.Equal(ScheduleChange.Conflict, await service.UpdateAsync(s.Id, Edit(s) with { Name = "stale" }, 0, now, default));
        Assert.Equal(ScheduleChange.Done, await service.UpdateAsync(s.Id, Edit(s) with { IntervalSeconds = 60 }, 1, now, default));
        Assert.Equal(now.AddSeconds(60), (await service.GetAsync(s.Id, 0, default))!.Schedule.NextUtc);
        Assert.Equal(ScheduleChange.NotFound, await service.UpdateAsync(Guid.NewGuid(), Edit(s), 0, now, default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(s.Id, Edit(s) with { DeadlineSeconds = 5 }, 2, now, default));
    }

    [Fact] public async Task Schedule_resume_does_not_replay_occurrences_missed_while_paused()
    {
        var s = await AddSchedule(x => { x.IntervalSeconds = 60; x.MisfirePolicy = "CatchUp"; }); var service = Schedules();
        Assert.Equal(ScheduleChange.Done, await service.SetEnabledAsync(s.Id, false, now, default));
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddHours(5), default));
        Assert.Empty((await service.GetAsync(s.Id, 0, default))!.Upcoming);
        Assert.Equal(ScheduleChange.Done, await service.SetEnabledAsync(s.Id, true, now.AddHours(5), default));
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddHours(5), default));
        var details = (await service.GetAsync(s.Id, 0, default))!;
        Assert.Equal(now.AddHours(5).AddSeconds(60), details.Schedule.NextUtc); Assert.Equal(5, details.Upcoming.Count);
        // Repeating the same state must not push the next run away.
        await service.SetEnabledAsync(s.Id, true, now.AddHours(5).AddSeconds(30), default);
        Assert.Equal(details.Schedule.NextUtc, (await service.GetAsync(s.Id, 0, default))!.Schedule.NextUtc);
    }

    [Fact] public async Task Schedule_run_now_leaves_the_calendar_alone_and_appears_in_history()
    {
        var s = await AddSchedule(x => x.NextUtc = now.AddHours(1)); var service = Schedules();
        var (change, jobId) = await service.RunNowAsync(s.Id, now, default);
        Assert.Equal(ScheduleChange.Done, change);
        var job = (await Claim())!; Assert.Equal(jobId, job.Id);
        await store.CompleteAsync(job, now.AddSeconds(2), null, default);
        var details = (await service.GetAsync(s.Id, 0, default))!;
        Assert.Equal(now.AddHours(1), details.Schedule.NextUtc);
        var run = Assert.Single(details.Runs);
        Assert.True(run.Manual); Assert.Equal("Succeeded", run.Outcome); Assert.InRange(run.DurationMilliseconds!.Value, 1900, 2100);
        Assert.True(await service.DeleteAsync(s.Id, default));
        await using var db = factory.CreateDbContext(); Assert.Empty(await db.ScheduleRuns.ToListAsync()); Assert.Equal(1, await db.Jobs.CountAsync());
    }

    [Fact] public async Task Deadline_alerts_once_for_a_run_that_did_not_succeed_in_time()
    {
        var s = await AddSchedule(x => x.DeadlineSeconds = 600); var service = Schedules();
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default));
        Assert.Equal(0, await service.CheckDeadlinesAsync(now.AddSeconds(599), default));
        Assert.True((await store.BackgroundWorkAsync(now.AddSeconds(600), default)).Deadlines);
        var raised = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Schedules().CheckDeadlinesAsync(now.AddSeconds(600), default)));
        Assert.Equal(1, raised.Sum());
        await using var db = factory.CreateDbContext();
        var alert = await db.Alerts.SingleAsync(); var run = await db.ScheduleRuns.SingleAsync();
        Assert.Equal((s.Id, "schedule_missed", run.JobId), (alert.ScheduleId!.Value, alert.ErrorCode, (Guid?)alert.JobId));
        Assert.True(run.Missed); Assert.False((await store.BackgroundWorkAsync(now.AddSeconds(600), default)).Deadlines);
    }

    [Fact] public async Task Deadline_is_quiet_after_a_timely_success_and_alerts_after_a_late_one()
    {
        await AddSchedule(x => x.DeadlineSeconds = 600); await store.DispatchSchedulesAsync(now, default);
        await store.CompleteAsync((await Claim())!, now.AddSeconds(5), null, default);
        Assert.Equal(0, await Schedules().CheckDeadlinesAsync(now.AddSeconds(700), default));
        await store.DispatchSchedulesAsync(now.AddHours(1), default);
        var late = (await store.ClaimAsync("w", now.AddHours(1), TimeSpan.FromHours(1), default))!;
        await store.CompleteAsync(late, now.AddHours(1).AddSeconds(601), null, default);
        Assert.Equal(1, await Schedules().CheckDeadlinesAsync(now.AddHours(1).AddSeconds(700), default));
    }

    [Fact] public async Task Deadline_alerts_when_the_occurrence_never_became_a_job_and_dispatch_later_reuses_the_run()
    {
        await AddSchedule(x => x.DeadlineSeconds = 60); await Add(); // One outstanding job fills the queue.
        var full = new JobStore(factory, runner: Microsoft.Extensions.Options.Options.Create(new RunnerOptions { MaxPendingJobs = 1 }));
        Assert.Equal(0, await full.DispatchSchedulesAsync(now.AddSeconds(60), default));
        var raised = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Schedules().CheckDeadlinesAsync(now.AddSeconds(60), default)));
        Assert.Equal(1, raised.Sum());
        Assert.Equal(0, await Schedules().CheckDeadlinesAsync(now.AddSeconds(90), default));
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddSeconds(120), default));
        Assert.Equal(0, await Schedules().CheckDeadlinesAsync(now.AddSeconds(200), default));
        await using var db = factory.CreateDbContext();
        var run = await db.ScheduleRuns.SingleAsync(); Assert.True(run.Missed); Assert.NotNull(run.JobId); Assert.Equal(1, await db.Alerts.CountAsync());
    }

    [Fact] public async Task Skipped_occurrence_is_recorded_and_alerts_only_with_a_deadline()
    {
        await AddSchedule(x => { x.MisfirePolicy = "Skip"; x.DeadlineSeconds = 60; });
        await AddSchedule(x => x.MisfirePolicy = "Skip");
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddMinutes(10), default));
        Assert.Equal(1, await Schedules().CheckDeadlinesAsync(now.AddMinutes(10), default));
        await using var db = factory.CreateDbContext(); Assert.Equal(2, await db.ScheduleRuns.CountAsync(x => x.JobId == null));
    }

    [Fact] public async Task Schedule_run_history_follows_retention()
    {
        await using (var db = factory.CreateDbContext())
        { db.ScheduleRuns.AddRange(new ScheduleRun { DueUtc = now.AddDays(-20) }, new ScheduleRun { DueUtc = now.AddDays(-1) }); await db.SaveChangesAsync(); }
        await store.MaintainAsync(now, 14, default);
        await using var verify = factory.CreateDbContext(); Assert.Equal(now.AddDays(-1), (await verify.ScheduleRuns.SingleAsync()).DueUtc);
    }

    [Fact] public async Task Schedule_operations_upgrade_preserves_schedules_and_alerts_and_is_repeatable()
    {
        var s = await AddSchedule(); await using var db = factory.CreateDbContext();
        db.Alerts.Add(new JobAlert { Id = Guid.NewGuid(), JobType = "old", NextDeliveryUtc = now }); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await UndoSetupAsync(db); await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ScheduleRuns\"; ALTER TABLE \"Schedules\" DROP COLUMN \"Name\"; ALTER TABLE \"Schedules\" DROP COLUMN \"DeadlineSeconds\"; ALTER TABLE \"Schedules\" DROP COLUMN \"Revision\"; ALTER TABLE \"Alerts\" DROP COLUMN \"ScheduleId\"; ALTER TABLE \"Jobs\" DROP COLUMN \"WakeRequested\";");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        var read = await db.Schedules.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, 0), (read.Id, read.Revision)); Assert.Null(read.Name);
        Assert.Equal("old", (await db.Alerts.AsNoTracking().SingleAsync()).JobType);
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default)); Assert.Equal(1, await db.ScheduleRuns.CountAsync());
        db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = s.Id, DueUtc = s.NextUtc });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); // One row per occurrence survives the upgrade.
    }
}
