namespace Runner.Contracts;

/// <summary>Handlers can execute more than once. Use JobId as an idempotency key for external side effects.</summary>
public interface IJobHandler
{
    /// <summary>Unique job type registered by a legacy handler.</summary>
    string Type { get; }
    /// <summary>Execute the business operation and honor cooperative cancellation.</summary>
    Task ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>Business input and host-managed execution services for one job attempt.</summary>
/// <param name="JobId">Stable ID shared by retries of the same job.</param>
/// <param name="Payload">JSON object supplied to this execution.</param>
/// <param name="Attempt">One-based attempt number.</param>
public sealed record JobContext(Guid JobId, string Payload, int Attempt)
{
    /// <summary>Optional centralized business log sink. Levels: Information, Warning, Error.</summary>
    public Func<string, string, CancellationToken, Task>? WriteLogAsync { get; init; }
    /// <summary>Optional JSON result sink, bounded to 64 KiB by the worker.</summary>
    public Action<string>? ReportResult { get; init; }
    /// <summary>Optional: checkpoints committed by earlier attempts of this job (key → JSON). Null when unavailable.</summary>
    public Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? LoadCheckpointsAsync { get; init; }
    /// <summary>
    /// Optional: durably records a JSON value under a key (≤ 400 chars, ≤ 256 KiB) while this attempt owns its lease.
    /// The first committed value for a key wins. Throws <see cref="OperationCanceledException"/> after lease loss.
    /// </summary>
    public Func<string, string, CancellationToken, Task>? SaveCheckpointAsync { get; init; }
    /// <summary>
    /// Optional: invokes a named host operation (for example <c>dbqueue.send</c>) with a JSON request and returns its JSON
    /// response. The host fences every call with this attempt's lease. Null when the host offers no operations.
    /// </summary>
    public Func<string, string, CancellationToken, Task<string>>? InvokeHostAsync { get; init; }
}
