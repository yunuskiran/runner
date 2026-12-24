using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

public static class Admission
{
    private static readonly string[] ReservedPrefixes = ["schedule:", "dbqueue:", "runner-flow:", "runner-hook:", ApplicationTrials.KeyPrefix];
    /// <summary>Keys that Runner assigns itself. A caller that took one could block a schedule, a queue delivery, a webhook or a child flow.</summary>
    public static bool ReservedKey(string? key) => key is not null && ReservedPrefixes.Any(x => key.StartsWith(x, StringComparison.Ordinal));

    // Call inside the enqueue transaction, before channel/job writes. Covers all API replicas.
    public static Task<int> LockAsync(RunnerDb db, CancellationToken ct) => db.ClusterLeases.Where(x => x.Name == "admission")
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.UntilUtc, x => x.UntilUtc), ct);

    public static async Task<bool> HasCapacityAsync(RunnerDb db, int incoming, int limit, CancellationToken ct) =>
        await db.Jobs.Where(x => x.State == JobState.Pending || x.State == JobState.Running || x.State == JobState.Blocked)
            .CountAsync(ct) <= limit - incoming;

    /// <summary>How many more jobs fit under <paramref name="limit"/> (Pending, Running and Blocked count). Call under <see cref="LockAsync"/>.</summary>
    public static async Task<int> FreeCapacityAsync(RunnerDb db, int limit, CancellationToken ct) =>
        Math.Max(0, limit - await db.Jobs.Where(x => x.State == JobState.Pending || x.State == JobState.Running || x.State == JobState.Blocked).CountAsync(ct));

    public static bool ValidQueue(string? queue) => queue is not null && queue.Length is > 0 and <= 64 && queue.All(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '-' or '_');
    public static void SetOrder(Job job) => job.PriorityUtc = job.CreatedUtc.AddMinutes(-job.Priority);
}
