using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
namespace Runner.Engine;

/// <summary>A new version of a program that runs after every successful run of the installed one, to compare the two.</summary>
public sealed class ApplicationTrial
{
    public string FileName { get; set; } = "";
    /// <summary>Settings that differ from the real run, for example another output folder. They win over those of the run.</summary>
    public Dictionary<string, string> Settings { get; set; } = [];
    /// <summary>Like <see cref="ApplicationDefinition.SecretSettings"/>; usually a connection to a test database.</summary>
    public Dictionary<string, string> SecretSettings { get; set; } = [];
}

/// <param name="Differences">Sentences; empty when the new version did the same.</param>
/// <param name="Of">The job whose run was repeated.</param>
public sealed record TrialResult(Guid Of, string[] Differences, ProcessResult? Run);
/// <param name="Differences">Null while the comparison has not finished; <paramref name="Problem"/> when it could not be made.</param>
public sealed record TrialView(Guid Id, Guid Of, DateTime CreatedUtc, JobState State, string[]? Differences, string? Problem);

/// <summary>
/// Runs the new version as a job of its own that depends on the real one: it starts when the real run has succeeded, never
/// delays it and never changes its outcome. What the new version does wrong is a difference, not a failed job.
/// </summary>
public sealed partial class ApplicationTrials(IDbContextFactory<RunnerDb> factory, ApplicationCommands commands, IOptions<RunnerOptions>? runner = null)
{
    public const string JobType = "runner.process", KeyPrefix = "trial:";
    private const int MaxDifferences = 5;

    // Values that differ in every run and say nothing about the work.
    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}|\b\d{4}-\d{2}-\d{2}T[\d:.]+(Z|[+-]\d{2}:?\d{2})?|\b\d{1,2}:\d{2}:\d{2}([.,]\d+)?|\b\d+([.,]\d+)? ?(ms|msec|milliseconds|seconds|sec|s)\b")] private static partial Regex Changing();

    private static string Prefix(string application) => KeyPrefix + (application.Length <= 64 ? application : RunFacts.Fingerprint(application)) + ":";

    /// <summary>Adds the job of the new version. Its key allows one for each real job, also when that one is attempted again.</summary>
    public async Task<bool> PlanAsync(Guid job, ProcessRequest request, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct); await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        var key = Prefix(request.Application) + job.ToString("N");
        if (await db.Jobs.AnyAsync(x => x.IdempotencyKey == key, ct) || !await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) return false;
        if (await db.Jobs.Where(x => x.Id == job).Select(x => new { x.Queue, x.Resource }).SingleOrDefaultAsync(ct) is not { } real) return false;
        var trial = new Job { Type = JobType, State = JobState.Blocked, Queue = real.Queue, Resource = real.Resource, Priority = -10, MaxAttempts = 1, CreatedUtc = now, AvailableUtc = now, IdempotencyKey = key,
            Payload = JsonSerializer.Serialize(request with { TrialOf = job, Version = null }, JsonSerializerOptions.Web) };
        Admission.SetOrder(trial);
        db.Jobs.Add(trial); db.JobDependencies.Add(new JobDependency { JobId = trial.Id, DependsOnJobId = job });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>The job of the new version: runs it and compares.</summary>
    public async Task<TrialResult> RunAsync(ProcessRequest request, JobContext context, CancellationToken ct)
    {
        ProcessResult? real;
        await using (var db = await factory.CreateDbContextAsync(ct))
            real = await db.Jobs.Where(x => x.Id == request.TrialOf && x.State == JobState.Succeeded).Select(x => x.ResultJson).SingleOrDefaultAsync(ct) is { } json ? JsonSerializer.Deserialize<ProcessResult>(json) : null;
        if (real is null) throw new JobExecutionException("trial_nothing_to_compare");
        ProcessResult? run = null; string? code;
        // Also when the new version was taken away, or its setup changed, before it could start: nobody needs an alert for that.
        try { (run, code) = await commands.TryAsync(request, context, ct); } catch (JobExecutionException e) { code = e.Code; }
        var differences = Compare(real, run, code);
        if (context.WriteLogAsync is { } write)
            await write(differences.Length == 0 ? "Information" : "Warning", differences.Length == 0 ? "The new version did the same as the installed one" : "The new version differs from the installed one\n" + string.Join('\n', differences), ct);
        return new(request.TrialOf!.Value, differences, run);
    }

    /// <summary>The last comparisons of an application, newest first.</summary>
    public async Task<List<TrialView>> ListAsync(string application, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct); var prefix = Prefix(application);
        var jobs = await db.Jobs.AsNoTracking().Where(x => x.IdempotencyKey!.StartsWith(prefix)).OrderByDescending(x => x.CreatedUtc).Take(20).Select(x => new { x.Id, x.IdempotencyKey, x.CreatedUtc, x.State, x.ErrorCode, x.ResultJson }).ToListAsync(ct);
        return [.. jobs.Select(x => new TrialView(x.Id, Guid.Parse(x.IdempotencyKey![prefix.Length..]), x.CreatedUtc, x.State, x.State == JobState.Succeeded ? UsualRuns.Parse<TrialResult>(x.ResultJson)?.Differences : null, x.ErrorCode))];
    }

    /// <param name="run">Null when the new version did not come to an end.</param>
    public static string[] Compare(ProcessResult real, ProcessResult? run, string? code)
    {
        var found = new List<string>();
        if (code is not null) found.Add($"The new version failed: {code}");
        if (run is null) return [.. found];
        found.AddRange(Lines("Output", real.StandardOutput, run.StandardOutput)); found.AddRange(Lines("Error output", real.StandardError, run.StandardError));
        foreach (var (name, title) in new[] { (UsualRuns.SqlCommands, "SQL commands"), (UsualRuns.HttpRequests, "HTTP requests"), (UsualRuns.Warnings, "Warnings"), (UsualRuns.LogLines, "Log lines") })
            // An unknown count is not zero: it is known only when Runner is attached to both.
            if (real.Measures?.TryGetValue(name, out var before) == true && run.Measures?.TryGetValue(name, out var after) == true && before != after)
                found.Add($"{title}: {Number(before)} → {Number(after)}");
        if (real.Milliseconds is { } old && run.Milliseconds is { } time && Math.Abs(time - old) > 2000 && (time > old * 1.5 || old > time * 1.5))
            found.Add($"Duration: {Seconds(old)} → {Seconds(time)}");
        return [.. found];
    }

    private static IEnumerable<string> Lines(string title, string before, string after)
    {
        string[] a = Split(before), b = Split(after); var count = 0;
        // Both are cut at the same length, so only what both of them hold is compared then.
        var cut = before.Length >= 8192 || after.Length >= 8192; var last = cut ? Math.Max(0, Math.Min(a.Length, b.Length) - 1) : Math.Max(a.Length, b.Length);
        for (var i = 0; i < last; i++)
        {
            string? x = i < a.Length ? a[i] : null, y = i < b.Length ? b[i] : null;
            if (x is not null && y is not null && Changing().Replace(x, "#") == Changing().Replace(y, "#")) continue;
            if (++count <= MaxDifferences) yield return $"{title}, line {i + 1}: {Short(x)} → {Short(y)}";
        }
        if (count > MaxDifferences) yield return $"{title}: {count - MaxDifferences} more lines differ";
    }
    private static string[] Split(string text) => text.Length == 0 ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
    private static string Short(string? text) => text is null ? "nothing" : $"\"{(text.Length > 120 ? text[..120] + "…" : text)}\"";
    private static string Number(double value) => value.ToString("#,0.##", CultureInfo.InvariantCulture);
    private static string Seconds(double milliseconds) => (milliseconds / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " s";
}
