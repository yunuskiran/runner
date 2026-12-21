using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>The parent of a child flow run: the waiting job, the step path and the nesting depth (1 for a direct child).</summary>
public sealed record FlowParent(Guid JobId, string Path, int Depth);

public sealed record FlowLaunch(int Status, Job? Job, string? Error);

/// <summary>
/// Enqueues a pinned flow version as a <c>runner.flow</c> job: payload validation, the admission lock, the outstanding
/// capacity check and idempotency, in the same order as <c>POST /api/jobs</c>. Used by the run endpoint, webhooks and child flows.
/// </summary>
public sealed class FlowLauncher(IEnumerable<IJobPayloadValidator> validators, IOptions<RunnerOptions> runner)
{
    public async Task<FlowLaunch> EnqueueAsync(RunnerDb db, string flow, int version, JsonNode? input, string? idempotencyKey, FlowParent? parent,
        DateTime now, CancellationToken ct)
    {
        if (input is not (null or JsonObject)) return new(400, null, "Flow input must be a JSON object");
        if (idempotencyKey is { Length: 0 or > 160 }) return new(400, null, "Idempotency key must be 1–160 characters");
        var payload = new JsonObject { ["flow"] = flow, ["version"] = version, ["input"] = input?.DeepClone() };
        if (parent is not null) payload["parent"] = JsonSerializer.SerializeToNode(parent, JsonSerializerOptions.Web);
        var text = payload.ToJsonString();
        using (var document = JsonDocument.Parse(text))
            foreach (var validator in validators.Where(x => x.Handles(FlowJobHandler.JobType)))
                if (await validator.ValidateAsync(FlowJobHandler.JobType, document.RootElement, db, ct) is { } error) return new(400, null, error);
        if (await ExistingAsync(db, idempotencyKey, text, ct) is { } known) return known;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await Admission.LockAsync(db, ct);
        if (await ExistingAsync(db, idempotencyKey, text, ct) is { } peer) return peer;
        if (!await Admission.HasCapacityAsync(db, 1, runner.Value.MaxPendingJobs, ct)) return new(409, null, "Outstanding job capacity reached");
        var job = new Job { Type = FlowJobHandler.JobType, Payload = text, CreatedUtc = now, AvailableUtc = now, IdempotencyKey = idempotencyKey };
        Admission.SetOrder(job);
        db.Jobs.Add(job);
        try { await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct); }
        catch (DbUpdateException) when (idempotencyKey is not null)
        {
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return await ExistingAsync(db, idempotencyKey, text, ct) ?? throw new InvalidOperationException("Idempotency conflict without a stored job");
        }
        return new(201, job, null);
    }

    private static async Task<FlowLaunch?> ExistingAsync(RunnerDb db, string? key, string payload, CancellationToken ct) =>
        key is null || await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct) is not { } existing ? null
            : existing.Type == FlowJobHandler.JobType && existing.Payload == payload ? new(200, existing, null)
            : new(409, null, "Key already used with a different job");
}
