using System.Globalization;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>When a schedule with <see cref="Schedule.ReadyBy"/> is looked at next, and what was expected the last time.</summary>
public sealed class ScheduleForecast
{
    public Guid ScheduleId { get; set; }
    public DateTime CheckUtc { get; set; }
    /// <summary>When the result will probably be there; null when it is there already or not enough is known.</summary>
    public DateTime? ExpectedUtc { get; set; }
    /// <summary>The time for which a warning was raised; there is one warning for each.</summary>
    public DateTime? WarnedUtc { get; set; }
}

/// <summary>
/// Warns before a result is late. The usual (median) duration of every run that is still to come before it, also of the
/// schedules that start it, is added up from the state of now. Nothing is estimated without <see cref="Needed"/> earlier runs.
/// </summary>
public static class RunForecast
{
    public const string Code = "will_be_late";
    public const int Needed = 3;
    private const int History = 20, MaxChain = 20, MaxCycles = 50;
    private static readonly TimeSpan Soon = TimeSpan.FromMinutes(1), Later = TimeSpan.FromMinutes(15), Window = TimeSpan.FromHours(24);

    public static bool Valid(string? time) => time is null || TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Looks at a schedule again soon after it was saved. Call in the transaction that saves it.</summary>
    public static async Task PlanAsync(RunnerDb db, Schedule schedule, DateTime now, CancellationToken ct)
    {
        await db.ScheduleForecasts.Where(x => x.ScheduleId == schedule.Id).ExecuteDeleteAsync(ct);
        if (schedule.ReadyBy is not null) db.ScheduleForecasts.Add(new ScheduleForecast { ScheduleId = schedule.Id, CheckUtc = now });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What the looked-at cycle comes to. <see cref="Expected"/> is null when a run on the way failed.</summary>
    private sealed record Outlook(bool Ready, DateTime? Expected, string[] Open, double Milliseconds, string? Failed);
    private sealed record RunState(Guid Schedule, DateTime DueUtc, Guid? CauseId, bool Waiting, bool Overlapped, JobState? State, DateTime? Finished, DateTime? Started, DateTime? Available);

    /// <returns>How many warnings were raised.</returns>
    public static async Task<int> CheckAsync(IDbContextFactory<RunnerDb> factory, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var due = await db.ScheduleForecasts.AsNoTracking().Where(x => x.CheckUtc <= now).OrderBy(x => x.CheckUtc).Take(100).ToListAsync(ct);
        if (due.Count == 0) return 0;
        var all = await db.Schedules.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var windows = await MaintenanceService.SinceAsync(db, now, ct); var usual = new Dictionary<Guid, double?>(); var raised = 0;
        foreach (var row in due)
        {
            if (!all.TryGetValue(row.ScheduleId, out var schedule) || schedule.ReadyBy is null || !TimeZoneInfo.TryFindSystemTimeZoneById(schedule.TimeZoneId, out var zone))
            { await db.ScheduleForecasts.Where(x => x.ScheduleId == row.ScheduleId).ExecuteDeleteAsync(ct); continue; }
            var time = TimeOnly.ParseExact(schedule.ReadyBy, "HH:mm", CultureInfo.InvariantCulture); var today = CalendarSchedule.LocalDate(now, zone);
            // A time that has passed since the planned look is still judged once: a run may have seemed in time until the last moment.
            var target = Enumerable.Range(-1, 3).Select(x => CalendarSchedule.ToUtc(today.AddDays(x), time, zone)).First(x => x > now || (x >= row.CheckUtc && x > now - Window));
            var (outlook, next) = await LookAsync(db, all, schedule, target, now, windows, usual, ct);
            var late = outlook is { Ready: false } && (outlook.Failed is not null || outlook.Expected > target) && row.WarnedUtc != target;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Competing schedulers look at the same row; only one of them settles it and warns.
            if (await db.ScheduleForecasts.Where(x => x.ScheduleId == row.ScheduleId && x.CheckUtc == row.CheckUtc).ExecuteUpdateAsync(s => s.SetProperty(x => x.CheckUtc, next)
                .SetProperty(x => x.ExpectedUtc, outlook is { Ready: false } ? outlook.Expected : null).SetProperty(x => x.WarnedUtc, late ? target : row.WarnedUtc), ct) == 0) continue;
            if (late)
            {
                db.Alerts.Add(new JobAlert { Id = Guid.NewGuid(), ScheduleId = schedule.Id, JobType = schedule.Type, ErrorCode = Code, CreatedUtc = now, NextDeliveryUtc = now, Detail = Text(outlook!, schedule.ReadyBy, target, zone) });
                await db.SaveChangesAsync(ct); raised++;
            }
            await tx.CommitAsync(ct);
        }
        return raised;
    }

    private static string Text(Outlook x, string readyBy, DateTime target, TimeZoneInfo zone)
    {
        if (x.Failed is not null) return $"\"{x.Failed}\" did not succeed, so the result will not be there by {readyBy} unless it runs again";
        var expected = TimeZoneInfo.ConvertTimeFromUtc(x.Expected!.Value, zone); var sameDay = DateOnly.FromDateTime(expected) == CalendarSchedule.LocalDate(target, zone);
        var minutes = Math.Max(1, (int)Math.Round(x.Milliseconds / 60000));
        return $"Expected at {expected.ToString(sameDay ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, needed by {readyBy}. Not finished yet: {string.Join(", ", x.Open.Select(o => $"\"{o}\""))} (usually {minutes} min{(x.Open.Length > 1 ? " together" : "")})";
    }

    private static async Task<(Outlook? Outlook, DateTime Next)> LookAsync(RunnerDb db, Dictionary<Guid, Schedule> all, Schedule schedule, DateTime target, DateTime now, List<MaintenanceWindow> windows, Dictionary<Guid, double?> usual, CancellationToken ct)
    {
        Outlook? best = null; var next = now + Later; var from = target - Window;
        foreach (var chain in Chains(all, schedule))
        {
            var ids = chain.Select(x => x.Id).ToArray(); var root = chain[0];
            var rows = await db.ScheduleRuns.AsNoTracking().Where(x => ids.Contains(x.ScheduleId) && x.DueUtc > from && x.DueUtc < target).OrderByDescending(x => x.DueUtc).Take(MaxCycles * chain.Count)
                .Select(x => new { x.ScheduleId, x.DueUtc, x.CauseId, x.Cause, x.Day, x.Manual, x.Waiting, x.Overlapped, x.JobId, Job = db.Jobs.Where(j => j.Id == x.JobId).Select(j => new { j.State, j.FinishedUtc, j.AvailableUtc }).FirstOrDefault(),
                    Started = db.Attempts.Where(a => a.JobId == x.JobId).Min(a => (DateTime?)a.StartedUtc) }).ToListAsync(ct);
            // Days that run again are about the past.
            var runs = rows.Where(x => x.Day is null || x.Cause is not null).Select(x => (x.Manual, x.Cause, Run: new RunState(x.ScheduleId, x.DueUtc, x.CauseId, x.Waiting, x.Overlapped, x.Job?.State, x.Job?.FinishedUtc, x.Started, x.Job?.AvailableUtc))).ToList();
            foreach (var id in ids) if (!usual.ContainsKey(id)) usual[id] = await UsualAsync(db, id, ct);
            // A run started by hand after the planned one can deliver the result, but it does not announce one.
            var starts = runs.Where(x => x.Run.Schedule == root.Id && x.Cause != RunCauses.After && !x.Run.Overlapped).ToList();
            var planned = starts.Where(x => !x.Manual || x.Cause == RunCauses.File).Select(x => x.Run.DueUtc).Concat(root.Enabled && root.NextUtc <= target ? [root.NextUtc] : []).DefaultIfEmpty(DateTime.MaxValue).Min();
            if (planned == DateTime.MaxValue) continue; // Nothing is due today by this way.
            starts.RemoveAll(x => x.Run.DueUtc < planned); 
            var outlooks = starts.Select(x => Follow(chain, x.Run, x.Run.DueUtc)).ToList();
            if (root.Enabled && root.NextUtc <= target)
            {
                if (root.NextUtc > now) next = Min(next, root.NextUtc); // Nothing is late before it was due.
                // Before the first run of the day there is nothing to say; between several runs a later one may still deliver.
                if (root.NextUtc <= now || outlooks.Count > 0) outlooks.Add(Follow(chain, null, root.NextUtc));
            }
            foreach (var outlook in outlooks.OfType<Outlook>()) if (best is null || Better(outlook, best)) best = outlook;

            Outlook? Follow(List<Schedule> path, RunState? run, DateTime at)
            {
                var clock = Max(now, at); var open = new List<string>(); double sum = 0; RunState? before = run;
                for (var i = 0; i < path.Count; i++)
                {
                    var step = path[i];
                    if (i > 0) before = before is null ? null : runs.Select(x => x.Run).Where(x => x.Schedule == step.Id && x.CauseId == path[i - 1].Id && x.DueUtc >= before.DueUtc && !x.Overlapped).MinBy(x => x.DueUtc);
                    if (before?.State == JobState.Succeeded) continue;
                    if (before?.State is JobState.DeadLetter or JobState.Cancelled) return new(false, null, [], 0, step.Name ?? step.Type);
                    if (usual[step.Id] is not { } milliseconds) return null;
                    var length = TimeSpan.FromMilliseconds(milliseconds); open.Add(step.Name ?? step.Type); sum += milliseconds;
                    if (before is { State: JobState.Running, Started: { } started }) clock = started + length > now ? started + length : now + Max(length / 10, Soon); // Longer than usual: the end is unknown, but not now.
                    else clock = Free(before?.Available is { } available ? Max(clock, available) : clock, windows) + length;
                }
                return open.Count == 0 ? new(true, null, [], 0, null) : new(false, clock, [.. open], sum, null);
            }
        }
        if (best is { Ready: false }) next = Min(next, target > now ? Min(target, now + Soon) : now + Soon);
        // The schedule's own failure has its own alert.
        if (best?.Failed is { } name && name == (schedule.Name ?? schedule.Type)) best = null;
        return (best, next);
    }

    private static bool Better(Outlook a, Outlook b) => a.Ready ? !b.Ready : !b.Ready && a.Expected is { } x && (b.Expected is not { } y || x < y);
    private static T Max<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) > 0 ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    /// <summary>Nothing starts during maintenance. The windows are ordered by their start.</summary>
    private static DateTime Free(DateTime at, List<MaintenanceWindow> windows) { foreach (var x in windows) if (x.FromUtc <= at && x.ToUtc > at) at = x.ToUtc; return at; }

    /// <summary>Every way that leads to the schedule through "when it succeeds, start", from the first schedule to this one.</summary>
    private static List<List<Schedule>> Chains(Dictionary<Guid, Schedule> all, Schedule last)
    {
        var found = new List<List<Schedule>>(); var open = new Stack<List<Schedule>>([[last]]);
        while (open.TryPop(out var chain) && found.Count < MaxCycles)
        {
            found.Add(chain); // It may have a timetable or a file of its own.
            if (chain.Count < MaxChain) foreach (var before in all.Values.Where(x => x.OnSuccessId == chain[0].Id)) open.Push([before, .. chain]);
        }
        return found;
    }

    /// <summary>The median time from the first start to the success, or null when too few runs are known.</summary>
    private static async Task<double?> UsualAsync(RunnerDb db, Guid schedule, CancellationToken ct)
    {
        var times = await db.ScheduleRuns.AsNoTracking().Where(x => x.ScheduleId == schedule && db.Jobs.Any(j => j.Id == x.JobId && j.State == JobState.Succeeded)).OrderByDescending(x => x.DueUtc).Take(History)
            .Select(x => new { Finished = db.Jobs.Where(j => j.Id == x.JobId).Select(j => j.FinishedUtc).FirstOrDefault(), Started = db.Attempts.Where(a => a.JobId == x.JobId).Min(a => (DateTime?)a.StartedUtc) }).ToListAsync(ct);
        var known = times.Where(x => x.Finished is not null && x.Started is not null).Select(x => Math.Max(0, (x.Finished!.Value - x.Started!.Value).TotalMilliseconds)).Order().ToArray();
        return known.Length < Needed ? null : known.Length % 2 == 1 ? known[known.Length / 2] : (known[known.Length / 2 - 1] + known[known.Length / 2]) / 2;
    }
}
