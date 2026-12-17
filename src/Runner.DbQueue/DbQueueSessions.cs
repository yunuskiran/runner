using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>Session locks and state for session-enabled queues (implemented in the sessions task).</summary>
public sealed class DbQueueSessions
{
    internal static Task<string> OwnedSessionAsync(RunnerDb db, string queue, string sessionLock, Job job, DateTime now, CancellationToken ct) =>
        throw DbQueueLimits.Error("dbqueue_session_lock_lost");
}
