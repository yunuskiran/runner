using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine.Packaging;
namespace Runner.Engine;

/// <summary>One reason a job is not running, in plain English, with structured facts (never payloads or results).</summary>
public sealed record JobBlocker(string Code, string Message, IReadOnlyDictionary<string, object?> Detail);

/// <summary>Why a job is (not) running: the first blocker in check order is <see cref="Code"/>; all are in <see cref="Blockers"/>.</summary>
public sealed record JobExplanation(string State, string Code, string Message, IReadOnlyDictionary<string, object?> Detail, IReadOnlyList<JobBlocker> Blockers)
{
    /// <summary>For a failed run of a schedule: what is different from its last successful run.</summary>
    public RunChanges? Changes { get; init; }
    /// <summary>For a failure of a schedule: how often it happened before and what helped.</summary>
    public FailureHistory? History { get; init; }
}

/// <summary>
/// Read-only diagnosis for one job. Each check mirrors one clause of the claim decision (<c>JobStore.Eligible</c> and the
/// claim-time channel checks) so the explanation matches what workers do. It runs only on request and never writes.
/// </summary>
public sealed class JobExplainer(IDbContextFactory<RunnerDb> factory, IOptions<RunnerOptions> runner, IOptions<PackageOptions>? packages = null, ClusterClock? clock = null)
{
    private const int MaxAhead = 1000, MaxNodes = 200;
    private static readonly IReadOnlyDictionary<string, object?> None = new Dictionary<string, object?>();

    public Task<JobExplanation?> ExplainAsync(Guid jobId, CancellationToken ct) => ExplainAsync(jobId, clock?.UtcNow ?? DateTime.UtcNow, ct);

    public async Task<JobExplanation?> ExplainAsync(Guid jobId, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await ExplainAsync(db, jobId, now, ct) is not { } why) return null;
        why = why with { History = await FailureHistoryStore.ReadAsync(db, jobId, now, ct) };
        return await db.RunDifferences.AsNoTracking().SingleOrDefaultAsync(x => x.JobId == jobId, ct) is { } difference ? why with { Changes = RunChanges.From(difference) } : why;
    }

    private async Task<JobExplanation?> ExplainAsync(RunnerDb db, Guid jobId, DateTime now, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => new
        {
            x.Id, x.Type, x.Queue, x.State, x.Attempts, x.MaxAttempts, x.AvailableUtc, x.LeaseUntilUtc, x.Worker, x.CancellationRequested,
            x.ErrorCode, x.PackageId, x.PackageVersion, x.PriorityUtc, x.CreatedUtc, x.Resource
        }).SingleOrDefaultAsync(ct);
        if (job is null) return null;
        var state = job.State.ToString();
        JobExplanation Single(string code, string message, IReadOnlyDictionary<string, object?>? detail = null)
        {
            var blocker = new JobBlocker(code, message, detail ?? None);
            return new(state, code, message, blocker.Detail, [blocker]);
        }

        switch (job.State)
        {
            case JobState.Succeeded:
                return Single("finished", $"Finished: succeeded after {Plural(job.Attempts, "attempt")}.");
            case JobState.DeadLetter:
                return Single("finished", $"Finished: dead-lettered after {job.Attempts} of {job.MaxAttempts} attempts ({job.ErrorCode ?? "no error code"}).",
                    new Dictionary<string, object?> { ["errorCode"] = job.ErrorCode });
            case JobState.Cancelled:
                return Single("finished", job.ErrorCode is null ? "Finished: cancelled." : $"Finished: cancelled ({job.ErrorCode}).",
                    new Dictionary<string, object?> { ["errorCode"] = job.ErrorCode });
            case JobState.Running when job.LeaseUntilUtc > now:
                return Single("running", $"Running on {job.Worker}; lease until {Time(job.LeaseUntilUtc!.Value)}.",
                    new Dictionary<string, object?> { ["worker"] = job.Worker, ["leaseUntilUtc"] = job.LeaseUntilUtc });
            case JobState.Running:
                var next = job.CancellationRequested ? "it will be cancelled on the next scheduler cycle"
                    : job.Attempts >= job.MaxAttempts ? "it will be dead-lettered on the next scheduler cycle" : "the next claim recovers it";
                return Single("lease_expired", $"Lease expired at {Time(job.LeaseUntilUtc ?? now)}; {next}.",
                    new Dictionary<string, object?> { ["worker"] = job.Worker, ["leaseUntilUtc"] = job.LeaseUntilUtc });
        }

        var blockers = new List<JobBlocker>();
        void Add(string code, string message, Dictionary<string, object?>? detail = null) => blockers.Add(new(code, message, detail ?? new()));

        // Eligible: !x.CancellationRequested && x.Attempts < x.MaxAttempts
        if (job.CancellationRequested) Add("cancellation_requested", "Cancellation requested; it will not start again.");
        if (job.Attempts >= job.MaxAttempts)
            Add("attempts_exhausted", $"No attempts left ({job.Attempts} of {job.MaxAttempts}).", new() { ["attempts"] = job.Attempts, ["maxAttempts"] = job.MaxAttempts });

        // Workflows.AdvanceAsync promotes Blocked jobs once every dependency succeeded.
        if (job.State == JobState.Blocked)
        {
            var dependencies = await db.JobDependencies.AsNoTracking().Where(d => d.JobId == job.Id)
                .Join(db.Jobs, d => d.DependsOnJobId, p => p.Id, (d, p) => new { p.Id, p.StepKey, p.State }).Take(100).ToListAsync(ct);
            var failed = dependencies.Where(x => x.State is JobState.DeadLetter or JobState.Cancelled).ToList();
            var waiting = dependencies.Where(x => x.State != JobState.Succeeded).ToList();
            if (failed.Count > 0)
                Add("waiting_for_dependency", $"Dependency {Steps(failed.Select(x => (x.StepKey, x.Id)))} failed; it will be cancelled on the next scheduler cycle.",
                    new() { ["failed"] = failed.Select(x => x.Id).ToArray() });
            else if (waiting.Count > 0)
                Add("waiting_for_dependency", $"Waiting for {(waiting.Count == 1 ? "step" : "steps")} {Steps(waiting.Select(x => (x.StepKey, x.Id)))} to succeed.",
                    new() { ["waitingFor"] = waiting.Select(x => x.Id).ToArray() });
            else Add("waiting_for_dependency", "Dependencies succeeded; it becomes pending on the next scheduler cycle.");
        }

        // Eligible: x.State == Pending && x.AvailableUtc <= now
        if (job.AvailableUtc > now)
            Add("not_due", $"{(job.Attempts > 0 ? "Retry scheduled at" : "Scheduled for")} {Time(job.AvailableUtc)} ({Until(job.AvailableUtc - now)}).",
                new() { ["availableUtc"] = job.AvailableUtc });

        // Eligible: no maintenance window
        if (await db.MaintenanceWindows.AsNoTracking().Where(x => x.FromUtc <= now && x.ToUtc > now).MaxAsync(x => (DateTime?)x.ToUtc, ct) is { } until)
            Add("maintenance", $"Maintenance: nothing starts until {Time(until)} ({Until(until - now)}).", new() { ["untilUtc"] = until });

        // Eligible: no other running job with the same resource
        if (job.Resource is { } resource && await db.Jobs.AsNoTracking().Where(x => x.Resource == resource && x.Id != job.Id && x.State == JobState.Running && x.LeaseUntilUtc > now).Select(x => new { x.Id, x.Type }).FirstOrDefaultAsync(ct) is { } user)
        {
            var name = await db.ScheduleRuns.Where(x => x.JobId == user.Id).Select(x => db.Schedules.Where(s => s.Id == x.ScheduleId).Select(s => s.Name).FirstOrDefault()).FirstOrDefaultAsync(ct) ?? user.Type;
            Add("resource_busy", $"Waiting for \"{resource}\": \"{name}\" is using it now.", new() { ["resource"] = resource, ["usedBy"] = user.Id });
        }

        // Eligible: package channel enabled, sequential lease free, running count under MaxConcurrency.
        if (job.PackageId is { } packageId)
        {
            var channel = await db.PluginChannels.AsNoTracking().SingleOrDefaultAsync(x => x.PackageId == packageId, ct);
            var detail = new Dictionary<string, object?> { ["packageId"] = packageId };
            if (packages?.Value.Enabled == false) Add("package_disabled", "Packages are disabled on this deployment.", detail);
            else if (channel is null) Add("package_disabled", $"Package \"{packageId}\" has no active channel.", detail);
            else if (!channel.Enabled) Add("package_disabled", $"Package \"{packageId}\" is paused.", detail);
            else if (channel.ExecutionMode == PluginExecutionMode.Sequential && channel.ExecutionLeaseUtc > now)
                Add("package_sequential_busy", $"Package \"{packageId}\" runs one job at a time; another is running until {Time(channel.ExecutionLeaseUtc!.Value)}.",
                    new(detail) { ["executionLeaseUtc"] = channel.ExecutionLeaseUtc });
            else if (channel.MaxConcurrency is { } limit)
            {
                var running = await db.Jobs.CountAsync(x => x.PackageId == packageId && x.State == JobState.Running && x.LeaseUntilUtc > now, ct);
                if (running >= limit)
                    Add("package_concurrency_full", $"Package \"{packageId}\" is at its concurrency limit ({running}/{limit} running).",
                        new(detail) { ["running"] = running, ["limit"] = limit });
            }
        }

        // Eligible (node claims): a live, non-draining node with the handler, the queue and a compatible package version.
        // Without node rows the deployment claims without placement, so these checks do not apply.
        var nodes = await db.WorkerNodes.AsNoTracking().OrderByDescending(x => x.HeartbeatUtc).Take(MaxNodes)
            .Select(x => new { x.Id, x.HeartbeatUtc, x.DrainRequested, x.CapabilitiesJson }).ToListAsync(ct);
        if (nodes.Count > 0)
        {
            var window = runner.Value.NodeHeartbeatSeconds * 3 + 5;
            var live = nodes.Where(x => x.HeartbeatUtc >= now.AddSeconds(-window)).ToList();
            if (live.Count == 0) Add("no_live_node", $"No worker node has sent a heartbeat in the last {window} s.", new() { ["windowSeconds"] = window });
            else
            {
                PluginManifest? manifest = null;
                if (job.PackageId is not null)
                {
                    var json = await db.PluginPackages.AsNoTracking().Where(x => x.PackageId == job.PackageId && x.Version == job.PackageVersion)
                        .Select(x => x.ManifestJson).SingleOrDefaultAsync(ct);
                    try { manifest = json is null ? null : PluginManifest.Parse(json); } catch (PackageException) { manifest = null; }
                }
                var handles = live.Where(x => Capabilities(x.CapabilitiesJson) is { } c && c.Handlers.Contains(job.Type) && c.Queues.Contains(job.Queue)).ToList();
                var capable = job.PackageId is null ? handles
                    : handles.Where(x => manifest is not null && manifest.Incompatibilities(Capabilities(x.CapabilitiesJson)!).Length == 0).ToList();
                if (handles.Count == 0)
                    Add("no_capable_node", $"No live node handles type \"{job.Type}\" on queue \"{job.Queue}\".", new() { ["type"] = job.Type, ["queue"] = job.Queue });
                else if (capable.Count == 0)
                    Add("no_capable_node", $"No live node can run package \"{job.PackageId}\" version {job.PackageVersion}.",
                        new() { ["packageId"] = job.PackageId, ["packageVersion"] = job.PackageVersion });
                else if (capable.All(x => x.DrainRequested))
                    Add("all_nodes_draining", "Every live node that can run it is draining.", new() { ["nodes"] = capable.Select(x => x.Id).ToArray() });
            }
        }

        if (blockers.Count == 0)
        {
            // Claims take the oldest priority first; placement is not considered here, so the count is an upper bound.
            var ahead = await db.Jobs.AsNoTracking().Where(x => x.State == JobState.Pending && !x.CancellationRequested && x.Attempts < x.MaxAttempts &&
                    x.AvailableUtc <= now && x.Id != job.Id &&
                    (x.PriorityUtc < job.PriorityUtc || (x.PriorityUtc == job.PriorityUtc && x.CreatedUtc < job.CreatedUtc)))
                .Select(x => x.Id).Take(MaxAhead).CountAsync(ct);
            var message = ahead switch
            {
                0 => "Ready to start; no eligible jobs are ahead of it.",
                1 => "Ready to start; 1 eligible job is ahead of it.",
                >= MaxAhead => $"Ready to start; at least {MaxAhead} eligible jobs are ahead of it.",
                _ => $"Ready to start; {ahead} eligible jobs are ahead of it."
            };
            return Single("ready", message, new Dictionary<string, object?> { ["ahead"] = ahead });
        }
        return new(state, blockers[0].Code, blockers[0].Message, blockers[0].Detail, blockers);
    }

    private static NodeCapabilities? Capabilities(string json)
    {
        try { return JsonSerializer.Deserialize<NodeCapabilities>(json, JsonSerializerOptions.Web); } catch (JsonException) { return null; }
    }

    private static string Time(DateTime utc) => utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
    private static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";
    private static string Steps(IEnumerable<(string? Step, Guid Id)> steps) =>
        string.Join(", ", steps.Take(3).Select(x => x.Step is { Length: > 0 } s ? $"\"{s}\"" : $"job {x.Id.ToString("N")[..8]}"));

    private static string Until(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) ? $"in {Math.Max(1, (int)Math.Ceiling(span.TotalSeconds))} s"
        : span < TimeSpan.FromHours(2) ? $"in {(int)Math.Round(span.TotalMinutes)} min"
        : $"in {(int)Math.Round(span.TotalHours)} h";
}
