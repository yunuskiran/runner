using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>One DB clock sample per node heartbeat; lease time advances using a monotonic local timestamp.</summary>
public sealed class ClusterClock(IDbContextFactory<RunnerDb> factory, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private DateTime anchorUtc;
    private long anchorTimestamp;
    public DateTime UtcNow
    {
        get { lock (gate) return anchorUtc == default ? time.GetUtcNow().UtcDateTime : anchorUtc + time.GetElapsedTime(anchorTimestamp); }
    }
    public async Task SynchronizeAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await SynchronizeAsync(db, ct);
    }

    /// <summary>Samples on a caller's context so a heartbeat can reuse one opened connection for the sample and its writes.</summary>
    public async Task SynchronizeAsync(RunnerDb db, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var sql = db.Database.IsSqlServer() ? "SELECT SYSUTCDATETIME() AS [Value]" : db.Database.IsNpgsql()
            ? "SELECT clock_timestamp() AS \"Value\"" : "SELECT strftime('%Y-%m-%d %H:%M:%f', 'now') AS \"Value\"";
        var sample = await db.Database.SqlQueryRaw<DateTime>(sql).SingleAsync(ct);
        Apply(sample, time.GetElapsedTime(started));
    }

    /// <summary>Starts a monotonic local timestamp for callers that sample the database clock inside their own batch.</summary>
    public long StartSample() => time.GetTimestamp();

    /// <summary>Anchors to a database clock value read between <paramref name="started"/> and now.</summary>
    public void Apply(DateTime sample, long started) => Apply(sample, time.GetElapsedTime(started));

    private void Apply(DateTime sample, TimeSpan elapsed)
    {
        if (elapsed > TimeSpan.FromSeconds(2)) throw new InvalidOperationException("Database clock sample exceeded the two-second uncertainty budget");
        lock (gate)
        {
            anchorUtc = DateTime.SpecifyKind(sample, DateTimeKind.Utc) + elapsed / 2;
            anchorTimestamp = time.GetTimestamp();
        }
    }
}
