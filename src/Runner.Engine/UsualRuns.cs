using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>What one successful run of a watched schedule did. Kept apart from the run history, which retention removes too early for weekly work.</summary>
public sealed class RunMeasurement
{
    public Guid JobId { get; set; }
    public Guid ScheduleId { get; set; }
    public DateTime FinishedUtc { get; set; }
    public string MeasuresJson { get; set; } = "{}";
    /// <summary>Fingerprints of the warnings, without their text; null when there were too many different ones.</summary>
    public string? WarningsJson { get; set; }
    /// <summary>Why the run was unusual, as sentences; null for a usual run.</summary>
    public string? UnusualJson { get; set; }
    /// <summary>An operator said that this unusual run was normal, so later runs may look like it.</summary>
    public bool Accepted { get; set; }
}

/// <summary>Compares a run with the earlier runs of the same schedule. Simple statistics on purpose: every alert can be explained in one sentence.</summary>
public static partial class UsualRuns
{
    public const string Code = "unusual_run", Duration = "duration", LogLines = "logLines", Warnings = "warnings", SqlCommands = "sqlCommands", HttpRequests = "httpRequests";
    /// <summary>Nothing is reported before this many usual runs are known; later runs are compared with the newest <see cref="Kept"/>.</summary>
    public const int Needed = 10, Kept = 200;
    public const int MaxMeasures = 20, MaxWarnings = 50;
    private const int MaxKnownWarnings = 40;

    public sealed record Sample(IReadOnlyDictionary<string, double> Measures, IReadOnlyCollection<string>? Warnings, bool Usual);

    /// <param name="warnings">Fingerprint → readable text of this run's warnings; null when they are not comparable.</param>
    public static List<string> Compare(IReadOnlyDictionary<string, double> run, IReadOnlyDictionary<string, string>? warnings, IReadOnlyList<Sample> history)
    {
        var reasons = new List<string>();
        var usual = history.Where(x => x.Usual).ToList();
        if (usual.Count < Needed) return reasons;
        foreach (var (name, value) in run.OrderBy(x => x.Key == Duration ? 0 : 1).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            var known = usual.Where(x => x.Measures.ContainsKey(name)).Select(x => x.Measures[name]).Order().ToArray();
            if (known.Length >= Needed && Unusual(name, value, known))
                reasons.Add($"{Describe(name, value)}; usually {Range(name, known[known.Length / 10], known[(known.Length - 1) - known.Length / 10])}");
        }
        // Each new warning is reported once: a run that was reported still makes its warnings known.
        var seen = history.Where(x => x.Warnings is not null).SelectMany(x => x.Warnings!).ToHashSet(StringComparer.Ordinal);
        if (warnings is not null && seen.Count <= MaxKnownWarnings)
        {
            var added = warnings.Where(x => !seen.Contains(x.Key)).Select(x => x.Value).ToList();
            reasons.AddRange(added.Take(3).Select(x => "New warning: " + (x.Length > 200 ? x[..200] + "…" : x)));
            if (added.Count > 3) reasons.Add($"{added.Count - 3} more new warnings");
        }
        return reasons;
    }

    private static bool Unusual(string name, double value, double[] known)
    {
        double least = known[0], most = known[^1], median = Median(known);
        // Median and median deviation: a few odd runs in the past do not widen what counts as usual.
        var spread = 4 * 1.4826 * Median([.. known.Select(x => Math.Abs(x - median)).Order()]);
        if (name != Warnings)
        {
            if (value == 0 && least >= 1 && name != Duration) return true;
            if (value < least * 0.67 && value < median / 3 && median - value > Math.Max(spread, name == Duration ? 2000 : 5)) return true;
        }
        return value > most * 1.5 && value > median * 3 && value - median > Math.Max(spread, name == Duration ? 30000 : 5);
    }

    private static double Median(double[] sorted) => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;

    private static string Describe(string name, double value) => name switch
    {
        Duration => "Took " + Time(value),
        LogLines => $"Wrote {Number(value)} log lines",
        Warnings => $"Wrote {Number(value)} warnings",
        SqlCommands => $"Ran {Number(value)} SQL commands",
        HttpRequests => $"Sent {Number(value)} HTTP requests",
        _ => $"{name} was {Number(value)}"
    };
    private static string Range(string name, double low, double high)
    {
        var (from, to) = name == Duration ? (Time(low), Time(high)) : (Number(low), Number(high));
        return from == to ? from : $"{from} to {to}";
    }
    private static string Number(double value) => value.ToString("#,0.##", CultureInfo.InvariantCulture);
    private static string Time(double milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalSeconds < 10 ? time.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s" : time.TotalMinutes < 1 ? $"{time.TotalSeconds:0} s"
            : time.TotalHours < 1 ? $"{(int)time.TotalMinutes} min {time.Seconds} s" : $"{(int)time.TotalHours} h {time.Minutes} min";
    }

    /// <summary>The part of a warning that stays the same from run to run: numbers, times and identifiers are left out.</summary>
    public static string Normalize(string text)
    {
        if (text.Length > 1000) text = text[..1000];
        text = Changing().Replace(text, "#");
        return text.Length > 300 ? text[..300] : text;
    }
    public static string Fingerprint(string normalized) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}|\b(?=[0-9a-fA-F]*\d)[0-9a-fA-F]{8,}\b|\d+([.,:\-/]\d+)*")] private static partial Regex Changing();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_. -]{0,59}$")] public static partial Regex MeasureName();

    public static Sample Read(RunMeasurement row) => new(Parse<Dictionary<string, double>>(row.MeasuresJson) ?? [], Parse<string[]>(row.WarningsJson), row.UnusualJson is null || row.Accepted);
    public static T? Parse<T>(string? json) where T : class
    { try { return json is null ? null : JsonSerializer.Deserialize<T>(json); } catch (JsonException) { return null; } }

    /// <summary>The schedule that created a job, from its reserved key; null for other jobs.</summary>
    public static Guid? ScheduleOf(Job job) => job.IdempotencyKey is { Length: > 46 } key && key.StartsWith("schedule:", StringComparison.Ordinal) && Guid.TryParse(key.AsSpan(9, 36), out var id) ? id : null;
}

/// <summary>What the running attempts of this worker did so far. The completing worker is the one that ran the attempt, so memory is enough.</summary>
public sealed class RunMeasures
{
    private sealed class Attempt
    {
        public readonly Dictionary<string, double> Reported = [];
        public readonly Dictionary<string, string> Warnings = [];
        public readonly Dictionary<string, string> Facts = new(StringComparer.Ordinal);
        public readonly List<string> Uses = [];
        public int Lines, WarningLines;
    }
    private readonly ConcurrentDictionary<Guid, Attempt> attempts = new();

    public void Begin(Job job) { if (UsualRuns.ScheduleOf(job) is not null && job.LeaseToken is { } token) attempts[token] = new(); }
    public void End(Job job) { if (job.LeaseToken is { } token) { attempts.TryRemove(token, out _); notes.TryRemove(token, out _); } }

    private readonly ConcurrentDictionary<Guid, string> notes = new();
    /// <summary>What <see cref="ApplicationRuns"/> has to report when this attempt succeeds; also for jobs without a schedule.</summary>
    internal void Note(Job job, string text) { if (job.LeaseToken is { } token) notes[token] = text; }
    internal string? NoteOf(Job job) => job.LeaseToken is { } token ? notes.GetValueOrDefault(token) : null;
    public bool Has(Job job) => job.LeaseToken is { } token && attempts.ContainsKey(token);

    /// <summary>Counts a log entry of the job itself.</summary>
    public void Log(Job job, string level, string message)
    {
        if (job.LeaseToken is not { } token || !attempts.TryGetValue(token, out var attempt)) return;
        lock (attempt) { attempt.Lines++; if (level is "Warning" or "Error") { attempt.WarningLines++; Warn(attempt, message); } }
    }

    /// <summary>Adds counts a handler reports. They replace the count of log entries, because an entry can hold many lines.</summary>
    public void Report(Job job, IEnumerable<KeyValuePair<string, double>> measures, IEnumerable<string> warnings)
    {
        if (job.LeaseToken is not { } token || !attempts.TryGetValue(token, out var attempt)) return;
        lock (attempt)
        {
            foreach (var (name, value) in measures)
                if (attempt.Reported.ContainsKey(name) || attempt.Reported.Count < UsualRuns.MaxMeasures) attempt.Reported[name] = attempt.Reported.GetValueOrDefault(name) + value;
            if (attempt.Reported.ContainsKey(UsualRuns.LogLines) && attempt.Lines > 0) { attempt.Lines = attempt.WarningLines = 0; attempt.Warnings.Clear(); }
            foreach (var text in warnings) Warn(attempt, text);
        }
    }

    /// <summary>What the attempt works with, for <see cref="RunChanges"/>.</summary>
    public void Report(Job job, Dictionary<string, string> facts, string[] uses)
    {
        if (job.LeaseToken is not { } token || !attempts.TryGetValue(token, out var attempt)) return;
        lock (attempt)
        {
            // Another version was started in the same attempt: the files of the first one do not count.
            if (facts.ContainsKey(RunFacts.Main)) attempt.Facts.Clear();
            foreach (var (name, value) in facts) if (attempt.Facts.ContainsKey(name) || attempt.Facts.Count < RunFacts.MaxFacts) attempt.Facts[name] = value;
            if (attempt.Uses.Count < 100) attempt.Uses.AddRange(uses);
        }
    }
    public (Dictionary<string, string> Facts, List<string> Uses) ReadFacts(Job job)
    {
        var attempt = attempts.GetValueOrDefault(job.LeaseToken ?? Guid.Empty) ?? new();
        lock (attempt) return (new(attempt.Facts, StringComparer.Ordinal), [.. attempt.Uses]);
    }

    private static void Warn(Attempt attempt, string text)
    { if (attempt.Warnings.Count <= UsualRuns.MaxWarnings) attempt.Warnings.TryAdd(UsualRuns.Fingerprint(UsualRuns.Normalize(text)), text); }

    /// <summary>The counts of an attempt, and its warnings unless there were too many different ones to compare.</summary>
    public (Dictionary<string, double> Measures, Dictionary<string, string>? Warnings) Read(Job job)
    {
        var attempt = attempts.GetValueOrDefault(job.LeaseToken ?? Guid.Empty) ?? new();
        lock (attempt)
        {
            var all = new Dictionary<string, double>(attempt.Reported);
            all.TryAdd(UsualRuns.LogLines, attempt.Lines); all.TryAdd(UsualRuns.Warnings, attempt.WarningLines);
            return (all, attempt.Warnings.Count > UsualRuns.MaxWarnings ? null : new(attempt.Warnings));
        }
    }
}

/// <summary><c>run.measure</c>: a handler, plugin or function reports what it did, for example <c>{"measures":{"rows":120}}</c>.</summary>
public sealed class RunMeasureOperation(RunMeasures measures) : IHostOperation
{
    public const string OperationName = "run.measure";
    public string Name => OperationName;
    public sealed record Request(Dictionary<string, double>? Measures, string[]? Warnings = null);

    public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct)
    {
        Request? request;
        try { request = JsonSerializer.Deserialize<Request>(requestJson, JsonSerializerOptions.Web); } catch (JsonException) { throw new JobExecutionException("invalid_measure"); }
        if (request is null || request.Measures?.Count > UsualRuns.MaxMeasures || request.Warnings?.Length > UsualRuns.MaxWarnings + 1 || request.Warnings?.Contains(null) == true ||
            request.Measures?.Any(x => x.Value < 0 || !double.IsFinite(x.Value) || x.Key == UsualRuns.Duration || !UsualRuns.MeasureName().IsMatch(x.Key)) == true) throw new JobExecutionException("invalid_measure");
        measures.Report(call.Job, request.Measures ?? [], request.Warnings ?? []);
        return Task.FromResult("{}");
    }
}

/// <summary>Records a successful run of a watched schedule and raises <c>unusual_run</c>, in the transaction that completes the job.</summary>
public sealed class UsualRunParticipant(RunMeasures measures) : IJobCompletionParticipant
{
    public bool HasWork(Job job) => measures.Has(job);

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        if (finalState != JobState.Succeeded || UsualRuns.ScheduleOf(job) is not { } scheduleId ||
            !await db.Schedules.AnyAsync(x => x.Id == scheduleId && x.WatchUnusual, ct)) return;
        var (run, warnings) = measures.Read(job);
        // Time spent waiting in a suspended flow is not work. After a suspend only the time is known for the whole run.
        var parts = await db.Attempts.AsNoTracking().Where(x => x.JobId == job.Id && (x.Id == job.LeaseToken || x.Outcome == "Suspended"))
            .Select(x => new { x.Id, x.StartedUtc, x.DurationMilliseconds }).ToListAsync(ct);
        if (parts.Count > 1) { run.Clear(); warnings = null; }
        run[UsualRuns.Duration] = Math.Round(parts.Sum(x => x.Id == job.LeaseToken ? Math.Max(0, (now - x.StartedUtc).TotalMilliseconds) : x.DurationMilliseconds ?? 0));
        var history = (await db.RunMeasurements.AsNoTracking().Where(x => x.ScheduleId == scheduleId).OrderByDescending(x => x.FinishedUtc).Take(UsualRuns.Kept).ToListAsync(ct))
            .Select(UsualRuns.Read).ToList();
        var reasons = UsualRuns.Compare(run, warnings, history);
        db.RunMeasurements.Add(new RunMeasurement { JobId = job.Id, ScheduleId = scheduleId, FinishedUtc = now, MeasuresJson = JsonSerializer.Serialize(run),
            WarningsJson = warnings is null ? null : JsonSerializer.Serialize(warnings.Keys), UnusualJson = reasons.Count == 0 ? null : JsonSerializer.Serialize(reasons) });
        if (reasons.Count == 0) return;
        ExecutionJournal.AddLog(db, job, "Unusual run\n" + string.Join('\n', reasons), now, "Warning");
        db.Alerts.Add(new JobAlert { Id = job.LeaseToken!.Value, JobId = job.Id, ScheduleId = scheduleId, JobType = job.Type, CreatedUtc = now, ErrorCode = UsualRuns.Code, NextDeliveryUtc = now });
    }
}
