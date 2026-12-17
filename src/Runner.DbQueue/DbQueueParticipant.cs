using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>Applies an attempt's queue work (sends, settlements, locks, session state) inside its completion transaction.</summary>
public sealed class DbQueueParticipant(DbQueueWork work) : IJobCompletionParticipant
{
    public bool HasWork(Job job) => work.Has(job.LeaseToken) || job.IdempotencyKey?.StartsWith(DbQueueRelay.KeyPrefix, StringComparison.Ordinal) == true;

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        var succeeded = finalState == JobState.Succeeded;
        await DbQueueStore.CompleteSendsAsync(db, job, succeeded, now, ct);
        // Session rows before message rows: receive and session takeover lock in the same order.
        await DbQueueSessions.CompleteSessionsAsync(db, job, succeeded, now, ct);
        await DbQueueReceiver.CompleteLocksAsync(db, job, succeeded, ct);
        if (finalState is JobState.Succeeded or JobState.DeadLetter) await DbQueueRelay.ReleaseInFlightAsync(db, job, ct);
        work.Clear(job.LeaseToken);
        work.Pulse();
    }
}
