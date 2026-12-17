using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private sealed class MarkerParticipant(bool work, bool fail = false) : IJobCompletionParticipant
    {
        public readonly List<JobState> Calls = [];
        public bool HasWork(Job job) => work;
        public Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
        {
            Calls.Add(finalState);
            if (fail) throw new InvalidOperationException("participant failed");
            db.JobLogs.Add(new JobLog { JobId = job.Id, LeaseToken = job.LeaseToken!.Value, Level = "Information", Message = "participant-marker", TimestampUtc = now });
            return Task.CompletedTask;
        }
    }

    private async Task<int> Markers(Guid jobId)
    {
        await using var db = factory.CreateDbContext();
        return await db.JobLogs.CountAsync(x => x.JobId == jobId && x.Message == "participant-marker");
    }

    [Fact] public async Task Participant_runs_inside_completion_transaction()
    {
        var participant = new MarkerParticipant(work: true);
        var withParticipant = new JobStore(factory, participants: [participant]);
        await Add(); var job = (await Claim())!;
        Assert.True(await withParticipant.CompleteAsync(job, now, null, default));
        Assert.Equal([JobState.Succeeded], participant.Calls);
        Assert.Equal(1, await Markers(job.Id));
    }

    [Fact] public async Task Participant_failure_rolls_back_completion()
    {
        var withParticipant = new JobStore(factory, participants: [new MarkerParticipant(work: true, fail: true)]);
        await Add(); var job = (await Claim())!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => withParticipant.CompleteAsync(job, now, null, default));
        await using var db = factory.CreateDbContext();
        Assert.Equal(JobState.Running, (await db.Jobs.SingleAsync(x => x.Id == job.Id)).State);
        Assert.Equal(0, await Markers(job.Id));
    }

    [Fact] public async Task Participant_not_called_when_lease_lost()
    {
        var participant = new MarkerParticipant(work: true);
        var withParticipant = new JobStore(factory, participants: [participant]);
        await Add(); var job = (await Claim())!;
        Assert.False(await withParticipant.CompleteAsync(job, now.AddSeconds(31), null, default));
        Assert.Empty(participant.Calls);
    }

    [Fact] public async Task Participant_sees_retry_and_deadletter_outcomes()
    {
        var participant = new MarkerParticipant(work: true);
        var withParticipant = new JobStore(factory, participants: [participant]);
        await Add(attempts: 2);
        Assert.True(await withParticipant.CompleteAsync((await Claim())!, now, "boom", default));
        Assert.True(await withParticipant.CompleteAsync((await Claim(now.AddMinutes(10)))!, now.AddMinutes(10), "boom", default));
        Assert.Equal([JobState.Pending, JobState.DeadLetter], participant.Calls);
    }

    [Fact] public async Task Participant_without_work_is_skipped()
    {
        var participant = new MarkerParticipant(work: false);
        var withParticipant = new JobStore(factory, participants: [participant]);
        await Add(); var job = (await Claim())!;
        Assert.True(await withParticipant.CompleteAsync(job, now, null, default));
        Assert.Empty(participant.Calls);
        await using var db = factory.CreateDbContext();
        Assert.Equal(JobState.Succeeded, (await db.Jobs.SingleAsync(x => x.Id == job.Id)).State);
    }
}
