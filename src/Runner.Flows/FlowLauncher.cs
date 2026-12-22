using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Flows;

/// <param name="Job">The new job, or the existing one for a repeated idempotency key.</param>
/// <param name="Error">Operator-facing reason when no job is returned.</param>
/// <param name="Conflict">True for a capacity or key conflict rather than invalid input.</param>
public sealed record FlowLaunch(Job? Job, string? Error = null, bool Conflict = false);

/// <summary>Queues one run of a pinned flow version, for the run endpoint, signed webhooks and child flows.</summary>
public sealed class FlowLauncher(IDbContextFactory<RunnerDb> factory, FlowPayloadValidator validator, IOptions<RunnerOptions>? runner = null, ClusterClock? clock = null)
{
    public const int MaxPayloadBytes = 300 * 1024;
    /// <summary>Reserved for Runner: ordinary submissions cannot use these prefixes.</summary>
    public const string ChildPrefix = "runner-flow:", HookPrefix = "runner-hook:";

    public static string ChildKey(Guid parent, string path) => $"{ChildPrefix}{parent:N}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))}";

    public async Task<FlowLaunch> EnqueueAsync(string flow, int version, JsonObject? input, string? idempotencyKey, FlowParent? parent, int maxAttempts, CancellationToken ct)
    {
        var request = new FlowRunRequest(flow, version, input is null ? default : JsonSerializer.SerializeToElement(input), parent);
        // An undefined JsonElement cannot be serialized, so an absent input is written as null.
        var payload = JsonSerializer.Serialize(input is null ? request with { Input = JsonSerializer.SerializeToElement<object?>(null) } : request, JsonSerializerOptions.Web);
        if (Encoding.UTF8.GetByteCount(payload) > MaxPayloadBytes) return new(null, "Flow input is too large");
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await validator.CheckAsync(request, db, ct) is { } error) return new(null, error);
        var now = clock?.UtcNow ?? DateTime.UtcNow;
        var job = new Job { Type = FlowJobHandler.JobType, Payload = payload, IdempotencyKey = idempotencyKey, MaxAttempts = maxAttempts, CreatedUtc = now, AvailableUtc = now };
        // A child runs where its parent runs: queue placement and priority carry over.
        if (parent is not null && await db.Jobs.Where(x => x.Id == parent.JobId).Select(x => new { x.Queue, x.Priority }).SingleOrDefaultAsync(ct) is { } origin)
            (job.Queue, job.Priority) = (origin.Queue, origin.Priority);
        Admission.SetOrder(job);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The admission lock serializes every enqueue, so the key check below cannot race with another launcher.
        await Admission.LockAsync(db, ct);
        if (idempotencyKey is not null && await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, ct) is { } existing)
            return existing.Type == job.Type && existing.Payload == job.Payload ? new(existing) : new(null, "Key already used with a different job", true);
        if (!await Admission.HasCapacityAsync(db, 1, runner?.Value.MaxPendingJobs ?? 100000, ct)) return new(null, "Outstanding job capacity reached", true);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(job);
    }

    public async Task<Job?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    }
}

/// <summary>Wakes the parent in the transaction that finishes a child flow.</summary>
public sealed class FlowChildParticipant : IJobCompletionParticipant
{
    public bool HasWork(Job job) => Parent(job) is not null;

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        if (finalState is JobState.Succeeded or JobState.DeadLetter && Parent(job) is { } parent) await JobStore.WakeAsync(db, parent, now, ct);
    }

    private static Guid? Parent(Job job) => job.Type == FlowJobHandler.JobType && job.IdempotencyKey?.StartsWith(FlowLauncher.ChildPrefix, StringComparison.Ordinal) == true &&
        Guid.TryParseExact(job.IdempotencyKey.AsSpan(FlowLauncher.ChildPrefix.Length, 32), "N", out var id) ? id : null;
}
