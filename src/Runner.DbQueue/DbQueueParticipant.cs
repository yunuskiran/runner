using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>Applies an attempt's queue work (sends, settlements, locks, session state) inside its completion transaction.</summary>
public sealed class DbQueueParticipant(DbQueueWork work) : IJobCompletionParticipant
{
    public bool HasWork(Job job) => work.Has(job.LeaseToken);

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        await DbQueueStore.CompleteSendsAsync(db, job, finalState == JobState.Succeeded, now, ct);
        work.Clear(job.LeaseToken);
    }
}
