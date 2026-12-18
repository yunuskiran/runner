using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>
/// Topic relay plus bounded maintenance. Idle polling backs off (1 s → 30 s) and wakes on local publishes; the idle
/// relay check is a read, and its cadence does not depend on the configured slot count.
/// </summary>
public sealed class DbQueueBackground(DbQueueStore store, DbQueueRelay relay, DbQueueWork work, ILogger<DbQueueBackground> log, ClusterClock? clock = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = new IdleBackoff(1000, 30, 50);
        var maintenance = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = clock?.UtcNow ?? DateTime.UtcNow;
                var done = await relay.FanOutAsync(now, stoppingToken) + await relay.DeliverAsync(now, stoppingToken);
                if (now >= maintenance) { done += await store.MaintainAsync(now, stoppingToken); maintenance = now.AddSeconds(15); }
                if (done > 0) { idle.Reset(); continue; }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError(e, "DbQueue relay failed"); }
            try { await work.WaitAsync(idle.Next(), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
