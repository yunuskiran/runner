using System.Threading.Channels;

namespace Runner.Engine;

/// <summary>A local latency hint. Durable DB polling remains the cross-node recovery path.</summary>
public sealed class QueueSignals
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropWrite });
    public void Pulse() => channel.Writer.TryWrite(true);
    public async Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(delay);
        try { await channel.Reader.ReadAsync(deadline.Token); return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }
}

/// <summary>
/// Jittered (±10%, mean equal to the configured delay) exponential idle delay from <c>minimumMilliseconds</c> to <c>maximumSeconds</c>. With a positive
/// <c>busyMilliseconds</c>, the first misses after work (<see cref="Reset"/>) start lower and double until they reach the
/// minimum, so a node that just drained its window re-checks a trickling queue quickly. A node that stays idle
/// returns to the configured minimum/maximum cadence after a handful of polls, so steady idle traffic is unchanged.
/// </summary>
public sealed class IdleBackoff(int minimumMilliseconds, int maximumSeconds, int busyMilliseconds = 0)
{
    private int misses;
    private bool busy;
    public void Reset() { misses = 0; busy = busyMilliseconds > 0 && busyMilliseconds < minimumMilliseconds; }
    public TimeSpan Next()
    {
        if (busy)
        {
            var hot = busyMilliseconds * Math.Pow(2, Math.Min(misses, 16));
            if (hot < minimumMilliseconds) { misses++; return TimeSpan.FromMilliseconds(hot * (0.9 + Random.Shared.NextDouble() * 0.2)); }
            busy = false; misses = 0;
        }
        return TimeSpan.FromMilliseconds(Math.Min(maximumSeconds * 1000,
            minimumMilliseconds * Math.Pow(2, Math.Min(misses++, 16))) * (0.9 + Random.Shared.NextDouble() * 0.2));
    }
}

public sealed class AlertSignals
{
    private readonly QueueSignals signals = new();
    public void Pulse() => signals.Pulse();
    public Task WaitAsync(TimeSpan delay, CancellationToken ct) => signals.WaitAsync(delay, ct);
}
