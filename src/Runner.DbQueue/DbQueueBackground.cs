using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>Bounded queue maintenance with idle backoff; its cadence does not depend on the configured slot count.</summary>
public sealed class DbQueueBackground(DbQueueStore store, ILogger<DbQueueBackground> log, ClusterClock? clock = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = new IdleBackoff(1000, 30);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var done = await store.MaintainAsync(clock?.UtcNow ?? DateTime.UtcNow, stoppingToken);
                if (done > 0) idle.Reset();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError(e, "DbQueue maintenance failed"); }
            try { await Task.Delay(idle.Next(), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
