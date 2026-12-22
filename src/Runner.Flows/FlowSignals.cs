using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>A message to one flow run, for example an approval. The first signal of a name wins.</summary>
public sealed class FlowSignal
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public string Name { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public string By { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}

public enum FlowSignalResult { Accepted, UnknownRun, UnknownSignal, Finished, Duplicate, TooLarge }
public sealed record FlowWait(string Step, string[] Signals, DateTime TimeoutUtc);

public sealed class FlowSignals(IDbContextFactory<RunnerDb> factory, ClusterClock? clock = null)
{
    public const int MaxPayloadBytes = 16 * 1024;
    /// <summary>Checkpoint key suffix under which a wait step records its signal names and time limit.</summary>
    public const string WaitSuffix = "#wait";

    public async Task<FlowSignalResult> SendAsync(Guid jobId, string name, string payloadJson, string by, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes) return FlowSignalResult.TooLarge;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Taking the job row first serializes signals for one run with each other and with its suspend.
        if (await db.Jobs.Where(x => x.Id == jobId && x.Type == FlowJobHandler.JobType).ExecuteUpdateAsync(s => s.SetProperty(x => x.Worker, x => x.Worker), ct) == 0) return FlowSignalResult.UnknownRun;
        var job = await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        var request = JsonSerializer.Deserialize<FlowRunRequest>(job.Payload, JsonSerializerOptions.Web)!;
        var definition = await db.Set<FlowRecord>().Where(x => x.Name == request.Flow && x.Version == request.Version).Select(x => x.DefinitionJson).SingleOrDefaultAsync(ct);
        // A misspelled name would otherwise be stored and never read.
        if (definition is null || !FlowParser.Parse(definition).All().Any(x => x.Type == "wait" && FlowParser.SignalNames(x).Contains(name, StringComparer.Ordinal))) return FlowSignalResult.UnknownSignal;
        if (job.State is JobState.Succeeded or JobState.Cancelled) return FlowSignalResult.Finished;
        if (await db.Set<FlowSignal>().AnyAsync(x => x.JobId == jobId && x.Name == name, ct)) return FlowSignalResult.Duplicate;
        var now = clock?.UtcNow ?? DateTime.UtcNow;
        db.Add(new FlowSignal { JobId = jobId, Name = name, PayloadJson = payloadJson, By = by.Length <= 200 ? by : by[..200], CreatedUtc = now });
        await db.SaveChangesAsync(ct);
        // A run that has not reached a wait keeps its own start or retry time; it finds the signal when it gets there.
        if (job.State == JobState.Running || await db.Checkpoints.AnyAsync(x => x.JobId == jobId && x.Key.EndsWith(WaitSuffix), ct))
            await JobStore.WakeAsync(db, jobId, now, ct);
        await tx.CommitAsync(ct);
        return FlowSignalResult.Accepted;
    }

    /// <summary>The earliest signal among <paramref name="names"/>, or null.</summary>
    public async Task<FlowSignal?> FindAsync(Guid jobId, string[] names, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<FlowSignal>().AsNoTracking().Where(x => x.JobId == jobId && names.Contains(x.Name)).OrderBy(x => x.CreatedUtc).ThenBy(x => x.Name).FirstOrDefaultAsync(ct);
    }

    /// <summary>Waits the run has reached that have neither ended nor been signalled; null for an unknown flow run.</summary>
    public async Task<IReadOnlyList<FlowWait>?> WaitsAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var state = await db.Jobs.Where(x => x.Id == jobId && x.Type == FlowJobHandler.JobType).Select(x => (JobState?)x.State).SingleOrDefaultAsync(ct);
        if (state is null) return null;
        if (state is not (JobState.Pending or JobState.Running)) return [];
        var reached = await db.Checkpoints.AsNoTracking().Where(x => x.JobId == jobId && x.Key.EndsWith(WaitSuffix)).ToListAsync(ct);
        var steps = reached.Select(x => x.Key[..^WaitSuffix.Length]).ToArray();
        var ended = await db.Checkpoints.Where(x => x.JobId == jobId && steps.Contains(x.Key)).Select(x => x.Key).ToListAsync(ct);
        var sent = await db.Set<FlowSignal>().Where(x => x.JobId == jobId).Select(x => x.Name).ToListAsync(ct);
        return [.. reached.Select(x =>
        {
            var value = JsonNode.Parse(x.ValueJson)!;
            return new FlowWait(x.Key[..^WaitSuffix.Length], [.. value["signals"]!.AsArray().Select(n => n!.GetValue<string>())],
                DateTimeOffset.Parse(value["resumeAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).UtcDateTime);
        }).Where(x => !ended.Contains(x.Step) && !x.Signals.Any(sent.Contains)).OrderBy(x => x.Step, StringComparer.Ordinal)];
    }
}
