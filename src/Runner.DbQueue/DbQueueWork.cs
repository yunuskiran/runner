using System.Collections.Concurrent;
namespace Runner.DbQueue;

/// <summary>
/// In-memory record of attempts (by lease token) that staged queue work in this process. Host calls run in the worker
/// process that completes the attempt, so completion can skip the queue participant without a database read.
/// Orphans left by a crashed process are cleaned by maintenance.
/// </summary>
public sealed class DbQueueWork
{
    private readonly ConcurrentDictionary<Guid, byte> leases = new();
    private readonly Runner.Engine.QueueSignals signals = new();
    /// <summary>Local wake-up hint for the relay (publish, session release). Cross-node work relies on bounded polling.</summary>
    public void Pulse() => signals.Pulse();
    public Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct) => signals.WaitAsync(delay, ct);
    public void Mark(Guid leaseToken) => leases.TryAdd(leaseToken, 0);
    public bool Has(Guid? leaseToken) => leaseToken is { } token && leases.ContainsKey(token);
    /// <summary>Up to <paramref name="max"/> tracked lease tokens, for maintenance to drop those whose attempt ended elsewhere.</summary>
    public IReadOnlyList<Guid> Snapshot(int max) => leases.Keys.Take(max).ToArray();
    public void Clear(Guid? leaseToken) { if (leaseToken is { } token) leases.TryRemove(token, out _); }
}
