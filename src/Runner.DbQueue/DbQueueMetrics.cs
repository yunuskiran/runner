using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>
/// Queue health as OTel gauges on <c>Meter("Runner")</c>, tagged with <c>queue</c>: ready messages, dead letters and the age
/// of the oldest ready message. One grouped read refreshes a snapshot at most every 60 s, for at most 200 queues, so an
/// exporter's collection does not reach the database each time. Tags carry queue names only, never message content.
/// </summary>
public sealed class DbQueueMetrics : IDisposable, IHostedService
{
    public const int MaxQueues = 200;
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private sealed record QueueHealth(string Queue, long Ready, long DeadLetter, double OldestReadyAgeSeconds);

    private readonly IDbContextFactory<RunnerDb> factory;
    private readonly Func<DateTime> utcNow;
    private readonly Lock gate = new();
    private IReadOnlyList<QueueHealth> snapshot = [];
    private DateTime? loadedUtc;

    public DbQueueMetrics(IDbContextFactory<RunnerDb> factory, Func<DateTime> utcNow)
    {
        this.factory = factory; this.utcNow = utcNow;
        Meter.CreateObservableGauge("runner.dbqueue.ready", () => Measure(x => x.Ready), "{message}", "Ready messages per queue");
        Meter.CreateObservableGauge("runner.dbqueue.deadletter", () => Measure(x => x.DeadLetter), "{message}", "Dead-lettered messages per queue");
        Meter.CreateObservableGauge("runner.dbqueue.oldest_ready_age", () => Measure(x => x.OldestReadyAgeSeconds), "s", "Age of the oldest ready message per queue");
    }

    public Meter Meter { get; } = new("Runner");

    private IEnumerable<Measurement<T>> Measure<T>(Func<QueueHealth, T> value) where T : struct =>
        Current().Select(x => new Measurement<T>(value(x), new KeyValuePair<string, object?>("queue", x.Queue)));

    private IReadOnlyList<QueueHealth> Current()
    {
        lock (gate)
        {
            var now = utcNow();
            if (loadedUtc is { } at && now - at < CacheFor && now >= at) return snapshot;
            loadedUtc = now; // also after a failure: a broken database is not retried on every collection
            try { snapshot = Load(now); } catch (Exception) { /* keep the last snapshot; metrics never fail the host */ }
            return snapshot;
        }
    }

    private List<QueueHealth> Load(DateTime now)
    {
        using var db = factory.CreateDbContext();
        var names = db.Set<DbQueueEntity>().AsNoTracking().OrderBy(x => x.Name).Select(x => x.Name).Take(MaxQueues).ToList();
        var groups = db.Set<DbQueueMessage>().AsNoTracking()
            .Where(x => names.Contains(x.QueueName) && ((x.State == DbQueueStates.Ready && x.VisibleUtc <= now) || x.State == DbQueueStates.DeadLetter))
            .GroupBy(x => new { x.QueueName, x.State })
            .Select(g => new { g.Key.QueueName, g.Key.State, Count = g.Count(), Oldest = g.Min(x => x.VisibleUtc) }).ToList();
        return names.Select(name =>
        {
            var ready = groups.SingleOrDefault(g => g.QueueName == name && g.State == DbQueueStates.Ready);
            var dead = groups.SingleOrDefault(g => g.QueueName == name && g.State == DbQueueStates.DeadLetter);
            return new QueueHealth(name, ready?.Count ?? 0, dead?.Count ?? 0, ready is null ? 0 : Math.Max(0, (now - ready.Oldest).TotalSeconds));
        }).ToList();
    }

    // Registered as a hosted service only so the gauges exist from startup.
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public void Dispose() => Meter.Dispose();
}
