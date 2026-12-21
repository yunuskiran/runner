using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    [Fact] public async Task Queue_gauges_report_counts_and_oldest_age_per_queue()
    {
        await CreateQueue("orders"); await CreateQueue("audit"); await CreateQueue("idle");
        await Publish("orders", "o1", visible: now.AddSeconds(-90)); await Publish("orders", "o2");
        await Publish("orders", "later", visible: now.AddMinutes(5)); // scheduled, not ready
        await Publish("audit", "a1");
        await using (var db = factory.CreateDbContext())
            await db.Set<DbQueueMessage>().Where(x => x.MessageId == "a1").ExecuteUpdateAsync(s => s.SetProperty(x => x.State, DbQueueStates.DeadLetter));

        var clock = now;
        using var metrics = new DbQueueMetrics(factory, () => clock);
        var seen = new Dictionary<(string, string), double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) => { if (instrument.Meter == metrics.Meter) l.EnableMeasurementEvents(instrument); };
        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags) if (tag.Key == "queue") seen[(instrument.Name, (string)tag.Value!)] = value;
        }
        listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i, v, t));
        listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
        listener.Start();

        listener.RecordObservableInstruments();
        Assert.Equal(2, seen[("runner.dbqueue.ready", "orders")]);
        Assert.Equal(0, seen[("runner.dbqueue.deadletter", "orders")]);
        Assert.Equal(90, seen[("runner.dbqueue.oldest_ready_age", "orders")], 1);
        Assert.Equal((0d, 1d), (seen[("runner.dbqueue.ready", "audit")], seen[("runner.dbqueue.deadletter", "audit")]));
        Assert.Equal((0d, 0d, 0d), (seen[("runner.dbqueue.ready", "idle")], seen[("runner.dbqueue.deadletter", "idle")], seen[("runner.dbqueue.oldest_ready_age", "idle")]));

        // Collections inside 60 s reuse the cached snapshot instead of querying again.
        await Publish("orders", "o3");
        listener.RecordObservableInstruments();
        Assert.Equal(2, seen[("runner.dbqueue.ready", "orders")]);
        clock = now.AddSeconds(61);
        listener.RecordObservableInstruments();
        Assert.Equal(3, seen[("runner.dbqueue.ready", "orders")]);
    }
}
