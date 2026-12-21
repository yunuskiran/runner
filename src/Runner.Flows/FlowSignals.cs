using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>A signal sent to a flow run. The first write for (job, name) wins; rows are deleted with their job.</summary>
public sealed class FlowSignal
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public string Name { get; set; } = "";
    public string PayloadJson { get; set; } = "null";
    public string? By { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed record FlowSignalOutcome(int Status, string? Error);
public sealed record FlowWait(string Path, string Signal, DateTime TimeoutUtc);

/// <summary>
/// Database side of waiting flow steps. Every signal write locks the waiting job's row first, and a suspending run reads
/// the signals after its own lock on that row (<see cref="FlowRunParticipant"/>), so a wake-up cannot fall in between.
/// </summary>
public sealed class FlowRunStore(IDbContextFactory<RunnerDb> factory, FlowLauncher launcher)
{
    public const int MaxSignalBytes = 16 * 1024;
    /// <summary>Key suffix of the checkpoint a wait records before it suspends; its output is recorded under the plain path.</summary>
    internal const string WaitSuffix = "#wait";
    /// <summary>Key suffix of a scope's recorded try or catch failure (<c>guard.try#failed</c>).</summary>
    internal const string FailedSuffix = "#failed";
    /// <summary>Marker signals written by a finished child run; ':' keeps them apart from operator signal names.</summary>
    internal static string ChildSignal(Guid childId) => $"child:{childId:N}";

    /// <summary>One child per parent run and step: <c>child:&lt;parent&gt;:&lt;path&gt;</c>, with long paths replaced by their hash.</summary>
    public static string ChildKey(Guid parentId, string path) => $"child:{parentId}:{path}" is { Length: <= 160 } key ? key
        : $"child:{parentId}:sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))}";

    /// <summary>Enqueues the pinned child run, or finds the one an earlier attempt enqueued.</summary>
    internal async Task<FlowLaunch> StartChildAsync(string flow, int version, JsonNode? input, FlowParent parent, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await launcher.EnqueueAsync(db, flow, version, input, ChildKey(parent.JobId, parent.Path), parent, now, ct);
    }

    /// <summary>
    /// Reads a child run for its waiting parent. The marker of an earlier completion is removed before the read: if the child
    /// was requeued, only its next completion wakes the parent; a completion after the removal writes a new marker.
    /// </summary>
    internal async Task<(JobState State, string? ResultJson)?> ReadChildAsync(Guid parentId, Guid childId, CancellationToken ct)
    {
        var marker = ChildSignal(childId);
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Set<FlowSignal>().Where(x => x.JobId == parentId && x.Name == marker).ExecuteDeleteAsync(ct);
        return await db.Jobs.AsNoTracking().Where(x => x.Id == childId).Select(x => new { x.State, x.ResultJson }).SingleOrDefaultAsync(ct) is { } child
            ? (child.State, child.ResultJson) : null;
    }

    /// <summary>Registration check: every pinned child version must exist and be enabled.</summary>
    public static async Task<string?> MissingChildAsync(RunnerDb db, FlowDocument flow, CancellationToken ct)
    {
        foreach (var action in FlowParser.Flatten(flow.Actions).Where(x => x.Type == "flow"))
        {
            var name = action.Settings["flow"]!.GetValue<string>(); var version = action.Settings["version"]!.GetValue<int>();
            if (!await db.Set<FlowRecord>().AnyAsync(x => x.Name == name && x.Version == version && x.Enabled, ct))
                return $"Action '{action.Name}': unknown or disabled child flow {name} v{version}";
        }
        return null;
    }

    public async Task<FlowSignalOutcome> SignalAsync(Guid jobId, string name, JsonNode? payload, string? by, DateTime now, CancellationToken ct)
    {
        var json = payload?.ToJsonString() ?? "null";
        if (Encoding.UTF8.GetByteCount(json) > MaxSignalBytes) return new(400, "Signal payload exceeds 16 KiB");
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await DefinitionAsync(db, jobId, ct) is not { } flow) return new(404, "Unknown flow run");
        if (!FlowParser.Flatten(flow.Actions).Any(a => a.Type == "wait" && a.Settings["signal"]!.GetValue<string>() == name))
            return new(404, "The flow has no wait for this signal");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await JobStore.WakeAsync(db, jobId, now, ct) == 0) return new(404, "Unknown flow run");
        var state = await db.Jobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.State).SingleAsync(ct);
        if (state is JobState.Succeeded or JobState.DeadLetter or JobState.Cancelled) return new(409, "The flow run is finished");
        if (await db.Set<FlowSignal>().AnyAsync(x => x.JobId == jobId && x.Name == name, ct)) return new(409, "Signal already received");
        if (await IsOverAsync(db, jobId, name, ct)) return new(409, "The wait for this signal is over");
        db.Add(new FlowSignal { JobId = jobId, Name = name, PayloadJson = json, By = by?[..Math.Min(by.Length, 200)], CreatedUtc = now });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(201, null);
    }

    /// <summary>Waits the run has reached and not finished; null when the job is not a flow run.</summary>
    public async Task<IReadOnlyList<FlowWait>?> WaitsAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var state = await db.Jobs.AsNoTracking().Where(x => x.Id == jobId && x.Type == FlowJobHandler.JobType).Select(x => (JobState?)x.State).SingleOrDefaultAsync(ct);
        if (state is null) return null;
        if (state is JobState.Succeeded or JobState.DeadLetter or JobState.Cancelled) return [];
        return [.. (await OpenWaitsAsync(db, jobId, ct)).Where(x => FlowParser.ActionName().IsMatch(x.Signal))];
    }

    internal async Task<JsonObject?> FindSignalAsync(Guid jobId, string name, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<FlowSignal>().AsNoTracking().SingleOrDefaultAsync(x => x.JobId == jobId && x.Name == name, ct) is { } signal
            ? new JsonObject { ["signal"] = name, ["payload"] = JsonNode.Parse(signal.PayloadJson), ["by"] = signal.By } : null;
    }

    /// <summary>The run reached the wait and left it: answered, timed out, or abandoned by a failure that a scope caught.</summary>
    private static async Task<bool> IsOverAsync(RunnerDb db, Guid jobId, string signal, CancellationToken ct)
    {
        if ((await OpenWaitsAsync(db, jobId, ct)).Any(x => x.Signal == signal)) return false;
        var reached = await db.Checkpoints.AsNoTracking().Where(x => x.JobId == jobId && x.Key.EndsWith(WaitSuffix)).Select(x => x.ValueJson).ToListAsync(ct);
        return reached.Any(x => JsonNode.Parse(x)!["signal"]!.GetValue<string>() == signal);
    }

    /// <summary>Waits the run can still continue from. A wait inside a list with a recorded failure is abandoned: nothing will read its signal.</summary>
    internal static async Task<List<FlowWait>> OpenWaitsAsync(RunnerDb db, Guid jobId, CancellationToken ct)
    {
        var rows = await db.Checkpoints.AsNoTracking().Where(x => x.JobId == jobId && x.Key.EndsWith(WaitSuffix) &&
                !db.Checkpoints.Any(done => done.JobId == jobId && done.Key + WaitSuffix == x.Key))
            .OrderBy(x => x.Key).Select(x => new { x.Key, x.ValueJson }).ToListAsync(ct);
        if (rows.Count == 0) return [];
        var failed = await db.Checkpoints.AsNoTracking().Where(x => x.JobId == jobId && x.Key.EndsWith(FailedSuffix)).Select(x => x.Key).ToListAsync(ct);
        rows.RemoveAll(x => failed.Any(f => x.Key.StartsWith(f[..^FailedSuffix.Length] + ".", StringComparison.Ordinal)));
        return rows.ConvertAll(x =>
        {
            var value = JsonNode.Parse(x.ValueJson)!;
            return new FlowWait(x.Key[..^WaitSuffix.Length], value["signal"]!.GetValue<string>(), DateTime.SpecifyKind(value["resumeAt"]!.GetValue<DateTime>(), DateTimeKind.Utc));
        });
    }

    private static async Task<FlowDocument?> DefinitionAsync(RunnerDb db, Guid jobId, CancellationToken ct)
    {
        var payload = await db.Jobs.AsNoTracking().Where(x => x.Id == jobId && x.Type == FlowJobHandler.JobType).Select(x => x.Payload).SingleOrDefaultAsync(ct);
        if (payload is null || JsonSerializer.Deserialize<FlowRunRequest>(payload, JsonSerializerOptions.Web) is not { } request) return null;
        var definition = await db.Set<FlowRecord>().AsNoTracking().Where(x => x.Name == request.Flow && x.Version == request.Version).Select(x => x.DefinitionJson).SingleOrDefaultAsync(ct);
        return definition is null ? null : FlowParser.Parse(definition);
    }
}

/// <summary>
/// Wakes the parent in the transaction that finishes a child run, and keeps a suspending run from sleeping through a
/// signal or child completion that arrived in the meantime. A child finalized outside completion (cancellation, or a lease
/// that expired on the last attempt) is found by the parent's periodic check instead.
/// </summary>
public sealed class FlowRunParticipant : IJobCompletionParticipant
{
    public bool HasWork(Job job) => Parent(job) is not null;

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        if (finalState == JobState.Pending || Parent(job) is not { } parent) return; // a retry is not the child's outcome
        if (await JobStore.WakeAsync(db, parent.JobId, now, ct) == 0) return; // the parent was deleted
        var marker = FlowRunStore.ChildSignal(job.Id);
        if (!await db.Set<FlowSignal>().AnyAsync(x => x.JobId == parent.JobId && x.Name == marker, ct))
            db.Add(new FlowSignal { JobId = parent.JobId, Name = marker, CreatedUtc = now });
    }

    private static FlowParent? Parent(Job job) => job.Type != FlowJobHandler.JobType || !job.Payload.Contains("\"parent\"", StringComparison.Ordinal) ? null
        : JsonSerializer.Deserialize<FlowRunRequest>(job.Payload, JsonSerializerOptions.Web)?.Parent;

    public async Task<bool> ResumeNowAsync(RunnerDb db, Job job, CancellationToken ct)
    {
        if (job.Type != FlowJobHandler.JobType) return false;
        var signals = await db.Set<FlowSignal>().AsNoTracking().Where(x => x.JobId == job.Id).Select(x => x.Name).ToListAsync(ct);
        // Only a wait the run already reached counts: a signal for a later step must not cut a delay short.
        return signals.Count > 0 && (await FlowRunStore.OpenWaitsAsync(db, job.Id, ct)).Any(x => signals.Contains(x.Signal));
    }
}
