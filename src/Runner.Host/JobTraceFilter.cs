using System.Collections.Concurrent;
using System.Diagnostics;
using OpenTelemetry;
namespace Runner.Host;

/// <summary>Bound from <c>Telemetry</c>: <c>SlowJobSeconds</c> and <c>SlowJobSecondsByType:{type}</c>.</summary>
public sealed class JobTraceOptions
{
    public double SlowJobSeconds { get; set; } = 30;
    public Dictionary<string, double> SlowJobSecondsByType { get; set; } = [];
    public int MaxSpansPerJob { get; set; } = 256;
    public int MaxBufferedJobs { get; set; } = 1000;
}

/// <summary>
/// Tail filter in front of the trace exporters: spans of a job's trace are held until its <c>job.execute</c> root ends, then
/// forwarded only when the job did not succeed (<c>runner.outcome</c>) or ran at least the slow threshold for its type.
/// Successful fast jobs leave only metrics. Memory is bounded: at most <see cref="JobTraceOptions.MaxBufferedJobs"/> traces
/// and <see cref="JobTraceOptions.MaxSpansPerJob"/> spans each; over a cap spans are dropped, never buffered. Spans outside
/// a job trace, and spans that end after their root, are dropped too.
/// </summary>
/// <remarks>
/// One filter per exporter, registered with the tracer provider as a batch export processor, so the SDK hands the exporter
/// its provider and resource (service.name, service.instance.id).
/// </remarks>
public sealed class JobTraceFilter(JobTraceOptions options, BaseExporter<Activity> exporter) : BatchActivityExportProcessor(exporter)
{
    public const string RootName = "job.execute";
    private sealed class Trace { public readonly List<Activity> Spans = []; public int Dropped; }
    private readonly ConcurrentDictionary<ActivityTraceId, Trace> traces = new();
    // Marks a job seen while the buffer was full: its spans are dropped, its root is still judged on its own.
    private static readonly Trace Full = new();
    // Guards the buffered-job count with the insert, so concurrent jobs cannot pass the cap together. This bounds local memory only.
    private readonly Lock gate = new();
    private int buffered;

    public int BufferedJobs => Volatile.Read(ref buffered);

    private Trace Open(Activity root, ActivityTraceId id)
    {
        if (traces.TryGetValue(id, out var open)) return open;
        lock (gate)
        {
            if (traces.TryGetValue(id, out open)) return open;
            // The root may have ended (and been judged) since RunningRoot: an entry now would never be removed.
            // Activity.Stop sets IsStopped before the root reaches OnExport, whose removal takes this same lock.
            if (root.IsStopped) return Full;
            open = buffered < options.MaxBufferedJobs ? new Trace() : Full;
            if (!ReferenceEquals(open, Full)) buffered++;
            traces[id] = open;
            return open;
        }
    }

    private static bool IsRoot(Activity activity) => activity.OperationName == RootName && activity.ParentSpanId == default;

    /// <summary>The running <c>job.execute</c> this span belongs to, found through its in-process parents.</summary>
    private static Activity? RunningRoot(Activity span)
    {
        var root = span.Parent;
        while (root is not null && !IsRoot(root)) root = root.Parent;
        return root is { IsStopped: false } ? root : null;
    }

    /// <summary>Receives recorded spans as they end; forwards a job's spans to the batch exporter only when its root qualifies.</summary>
    protected override void OnExport(Activity data)
    {
        if (!IsRoot(data))
        {
            if (RunningRoot(data) is not { } root) return; // outside a job, or its root already ended
            var open = Open(root, data.TraceId);
            if (!ReferenceEquals(open, Full))
                lock (open) { if (open.Spans.Count < options.MaxSpansPerJob) open.Spans.Add(data); else open.Dropped++; }
            return;
        }
        Trace? trace;
        lock (gate) { if (traces.TryRemove(data.TraceId, out trace) && !ReferenceEquals(trace, Full)) buffered--; }
        if (!Keep(data)) return;
        Activity[] spans = [];
        if (trace is not null && !ReferenceEquals(trace, Full)) lock (trace) { spans = [.. trace.Spans]; if (trace.Dropped > 0) data.SetTag("runner.spans_dropped", trace.Dropped); }
        foreach (var span in spans) base.OnExport(span);
        base.OnExport(data);
    }

    private bool Keep(Activity root)
    {
        if (root.GetTagItem("runner.outcome") as string != "succeeded") return true;
        var threshold = root.GetTagItem("runner.job.type") is string type && options.SlowJobSecondsByType.TryGetValue(type, out var own) ? own : options.SlowJobSeconds;
        return root.Duration.TotalSeconds >= threshold;
    }
}
