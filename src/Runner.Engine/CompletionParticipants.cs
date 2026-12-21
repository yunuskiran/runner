namespace Runner.Engine;

/// <summary>
/// Lets a module commit its own rows atomically with a lease-fenced job completion (for example publishing outbox
/// messages only when the attempt succeeded). Called inside the completion transaction after the fenced job update
/// succeeded and before commit; an exception rolls the completion back.
/// </summary>
public interface IJobCompletionParticipant
{
    /// <summary>
    /// In-memory check for work staged by this attempt. Host operations run in the worker process that completes the
    /// attempt, so no database read is needed; when every participant answers false the single-round-trip path is kept.
    /// </summary>
    bool HasWork(Job job);

    /// <param name="finalState">Succeeded, Pending (retry scheduled) or DeadLetter.</param>
    Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct);

    /// <summary>
    /// Asked inside the suspend transaction, after the job row is locked: true makes the job claimable at once because what
    /// it waits for already arrived. Writers that wake a job lock the same row (<see cref="JobStore.WakeAsync"/>) before
    /// they store the event, so an event is either seen here or wakes the suspended job.
    /// </summary>
    Task<bool> ResumeNowAsync(RunnerDb db, Job job, CancellationToken ct) => Task.FromResult(false);
}
