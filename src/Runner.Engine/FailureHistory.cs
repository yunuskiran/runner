using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>A run of a schedule that failed for good, and what somebody wrote about its solution.</summary>
public sealed class ScheduleFailure
{
    public const int KeptDays = 400, MaxSolution = 1000;
    /// <summary>The lease token of the attempt.</summary>
    public Guid Id { get; set; }
    public Guid ScheduleId { get; set; }
    public Guid JobId { get; set; }
    public string ErrorCode { get; set; } = "";
    /// <summary>Of the most telling log line without its numbers; the line itself is not stored here.</summary>
    public string Fingerprint { get; set; } = "";
    public DateTime FailedUtc { get; set; }
    public string? Solution { get; set; }
    public string? SolvedBy { get; set; }
    public DateTime? SolvedUtc { get; set; }
}

/// <param name="Count">Failures of this kind in the last <paramref name="Days"/> days, with this one.</param>
/// <param name="Text">The same as a sentence.</param>
/// <param name="Solution">The newest note about this kind of failure.</param>
public sealed record FailureHistory(int Count, int Days, DateTime? PreviousUtc, string Text, string? Solution, string? SolvedBy, DateTime? SolvedUtc);

public sealed partial class FailureHistoryStore(IDbContextFactory<RunnerDb> factory)
{
    private const int Days = 90;

    // Ids, hexadecimal values and numbers differ between two failures with the same cause.
    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}|0x[0-9a-fA-F]+|\d+")] private static partial Regex Changing();

    /// <summary>Two failures are of the same kind when this and their code are equal.</summary>
    public static string Fingerprint(IEnumerable<(string Level, string Message)> log)
    {
        // Runner's own lines about the attempt say the same every time.
        var lines = log.Where(x => x.Level is "Error" or "Warning" && !x.Message.StartsWith("Execution ", StringComparison.Ordinal))
            .SelectMany(x => x.Message.Split('\n').Select(line => (x.Level, Line: line.Trim()))).Where(x => x.Line.Length > 0).ToList();
        var line = lines.Find(x => x.Line.Contains("Exception", StringComparison.Ordinal)).Line ?? lines.FindLast(x => x.Level == "Error").Line ?? lines.LastOrDefault().Line ?? "";
        line = Changing().Replace(line, "#");
        return RunFacts.Fingerprint(line.Length > 300 ? line[..300] : line);
    }

    /// <summary>Null when the job is no failed run of a schedule.</summary>
    public static async Task<FailureHistory?> ReadAsync(RunnerDb db, Guid job, DateTime now, CancellationToken ct)
    {
        if (await db.ScheduleFailures.AsNoTracking().Where(x => x.JobId == job).OrderByDescending(x => x.FailedUtc).FirstOrDefaultAsync(ct) is not { } failure) return null;
        var same = db.ScheduleFailures.AsNoTracking().Where(x => x.ScheduleId == failure.ScheduleId && x.ErrorCode == failure.ErrorCode && x.Fingerprint == failure.Fingerprint);
        var since = now.AddDays(-Days); var times = await same.Where(x => x.FailedUtc > since && x.FailedUtc <= failure.FailedUtc).OrderByDescending(x => x.FailedUtc).Select(x => x.FailedUtc).Take(1000).ToListAsync(ct);
        var solved = await same.Where(x => x.Solution != null).OrderByDescending(x => x.SolvedUtc).Select(x => new { x.Solution, x.SolvedBy, x.SolvedUtc }).FirstOrDefaultAsync(ct);
        string? pattern = null;
        if (times.Count >= 3)
        {
            var id = await db.Schedules.Where(x => x.Id == failure.ScheduleId).Select(x => x.TimeZoneId).SingleOrDefaultAsync(ct);
            var zone = id is not null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found) ? found : TimeZoneInfo.Utc; var runs = await db.ScheduleRuns.AsNoTracking().Where(x => x.ScheduleId == failure.ScheduleId).OrderByDescending(x => x.DueUtc).Select(x => x.DueUtc).Take(200).ToListAsync(ct);
            pattern = Pattern([.. times.Select(x => CalendarSchedule.LocalDate(x, zone))], [.. runs.Select(x => CalendarSchedule.LocalDate(x, zone))]);
        }
        var text = times.Count <= 1 ? $"No, this error is new in the last {Days} days" : $"{times.Count} times in the last {Days} days{pattern}";
        return new(Math.Max(1, times.Count), Days, times.Count > 1 ? times[1] : null, text, solved?.Solution, solved?.SolvedBy, solved?.SolvedUtc);
    }

    /// <summary>A day that all failures have in common says something only if the schedule runs on other days too.</summary>
    public static string? Pattern(IReadOnlyList<DateOnly> failures, IReadOnlyList<DateOnly> runs)
    {
        var days = failures.Distinct().ToList(); if (days.Count < 3) return null;
        if (days.TrueForAll(x => x.DayOfWeek == days[0].DayOfWeek) && runs.Any(x => x.DayOfWeek != days[0].DayOfWeek)) return ", always on " + days[0].ToString("dddd", CultureInfo.InvariantCulture);
        return days.TrueForAll(x => x.Day == days[0].Day) && runs.Any(x => x.Day != days[0].Day) ? $", always on day {days[0].Day} of the month" : null;
    }

    public async Task<bool> SolveAsync(Guid job, string text, string by, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var id = await db.ScheduleFailures.Where(x => x.JobId == job).OrderByDescending(x => x.FailedUtc).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        return id is not null && await db.ScheduleFailures.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Solution, text).SetProperty(x => x.SolvedBy, by.Length > 256 ? by[..256] : by).SetProperty(x => x.SolvedUtc, now), ct) == 1;
    }
}

/// <summary>Remembers a failure in the transaction that ends the job.</summary>
public sealed class FailureParticipant : IJobCompletionParticipant
{
    public bool HasWork(Job job) => job.Attempts >= job.MaxAttempts && UsualRuns.ScheduleOf(job) is not null;

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        if (finalState != JobState.DeadLetter || job.LeaseToken is not { } token || UsualRuns.ScheduleOf(job) is not { } schedule) return;
        // Not from the claimed copy: that one still has the code of the attempt before.
        var code = await db.Jobs.Where(x => x.Id == job.Id).Select(x => x.ErrorCode).SingleOrDefaultAsync(ct) ?? "handler_failed";
        var log = await db.JobLogs.AsNoTracking().Where(x => x.LeaseToken == token && (x.Level == "Error" || x.Level == "Warning")).OrderBy(x => x.TimestampUtc).Select(x => new { x.Level, x.Message }).Take(300).ToListAsync(ct);
        db.ScheduleFailures.Add(new ScheduleFailure { Id = token, ScheduleId = schedule, JobId = job.Id, ErrorCode = code.Length > 256 ? code[..256] : code, Fingerprint = FailureHistoryStore.Fingerprint(log.Select(x => (x.Level, x.Message))), FailedUtc = now });
    }
}
