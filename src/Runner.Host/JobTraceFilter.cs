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
public sealed class JobTraceFilter(JobTraceOptions options, BaseProcessor<Activity> exporters) : BaseProcessor<Activity>
{
    public const string RootName = "job.execute";
    private sealed class Trace { public readonly List<Activity> Spans = []; public int Dropped; }
    private readonly ConcurrentDictionary<ActivityTraceId, Trace> traces = new();

    public int BufferedJobs => traces.Count;

    private static bool IsRoot(Activity activity) => activity.OperationName == RootName && activity.ParentSpanId == default;

    public override void OnStart(Activity data)
    {
        if (IsRoot(data) && traces.Count < options.MaxBufferedJobs) traces.TryAdd(data.TraceId, new Trace());
    }

    public override void OnEnd(Activity data)
    {
        if (!IsRoot(data))
        {
            if (traces.TryGetValue(data.TraceId, out var open))
                lock (open) { if (open.Spans.Count < options.MaxSpansPerJob) open.Spans.Add(data); else open.Dropped++; }
            return;
        }
        traces.TryRemove(data.TraceId, out var trace);
        if (!Keep(data)) return;
        Activity[] spans = [];
        if (trace is not null) lock (trace) { spans = [.. trace.Spans]; if (trace.Dropped > 0) data.SetTag("runner.spans_dropped", trace.Dropped); }
        foreach (var span in spans) exporters.OnEnd(span);
        exporters.OnEnd(data);
    }

    private bool Keep(Activity root)
    {
        if (root.GetTagItem("runner.outcome") as string != "succeeded") return true;
        var threshold = root.GetTagItem("runner.job.type") is string type && options.SlowJobSecondsByType.TryGetValue(type, out var own) ? own : options.SlowJobSeconds;
        return root.Duration.TotalSeconds >= threshold;
    }

    protected override bool OnForceFlush(int timeoutMilliseconds) => exporters.ForceFlush(timeoutMilliseconds);
    protected override bool OnShutdown(int timeoutMilliseconds) => exporters.Shutdown(timeoutMilliseconds);
    protected override void Dispose(bool disposing) { if (disposing) exporters.Dispose(); base.Dispose(disposing); }
}
