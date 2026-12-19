using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
namespace Runner.Engine;

/// <summary>A finished child-process span sent to the parent: name, timing, status and allow-listed tags only.</summary>
public sealed record ChildSpan(string Name, DateTime StartUtc, double DurationMs, string Status, Dictionary<string, string> Tags);

/// <summary>
/// Process-mode tracing. The child starts <c>job.child</c> under the parent's <c>traceparent</c>, listens for the spans of that
/// trace (its own, plugin and framework spans) and sends at most <see cref="MaxSpans"/> to the parent before it reports the
/// outcome. The parent recreates them under <c>job.execute</c>. Tags outside the allow list (URLs, payloads, SQL) are dropped;
/// malformed or surplus spans are ignored, so tracing never fails a job.
/// </summary>
public sealed class ChildSpans : IDisposable
{
    public const int MaxSpans = 256;
    private const int MaxTags = 16, MaxName = 128, MaxValue = 256;
    private static readonly ActivitySource Source = new("Runner.Child");
    private static readonly HashSet<string> AllowedTags = ["http.request.method", "http.response.status_code", "server.address", "server.port",
        "error.type", "db.system", "db.operation.name"];
    private readonly ActivityListener? listener;
    private readonly Activity? root;
    private readonly ConcurrentQueue<ChildSpan> finished = new();
    private int count;

    public ChildSpans(string? traceParent)
    {
        if (traceParent is null || !ActivityContext.TryParse(traceParent, null, out var parent)) return;
        listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> o) => o.TraceId == parent.TraceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = a => { if (a.TraceId == parent.TraceId && Interlocked.Increment(ref count) <= MaxSpans) finished.Enqueue(From(a)); }
        };
        ActivitySource.AddActivityListener(listener);
        root = Source.StartActivity("job.child", ActivityKind.Internal, parent);
    }

    public Activity? HostCall(string operation) => root is null ? null : Source.StartActivity("host.call")?.SetTag("runner.host.operation", operation);

    /// <summary>Ends <c>job.child</c> with the outcome and sends the collected spans; call before the final protocol message.</summary>
    public async Task FlushAsync(Func<ChildMessage, Task> send, string outcome)
    {
        if (root is null) return;
        JobTelemetry.End(root, outcome);
        root.Stop();
        listener?.Dispose();
        while (finished.TryDequeue(out var span)) await send(new("span", JsonSerializer.Serialize(span)));
    }

    public void Dispose() { root?.Dispose(); listener?.Dispose(); }

    private static ChildSpan From(Activity a) => new(Trim(a.DisplayName, MaxName), a.StartTimeUtc, a.Duration.TotalMilliseconds, a.Status.ToString(),
        a.TagObjects.Where(t => Allowed(t.Key) && t.Value is not null).Take(MaxTags).ToDictionary(t => t.Key, t => Trim(t.Value!.ToString()!, MaxValue)));

    private static bool Allowed(string key) => key.StartsWith("runner.", StringComparison.Ordinal) || AllowedTags.Contains(key);
    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>Parent side: recreates a child span under <paramref name="parent"/> (<c>job.execute</c>); bad input is ignored.</summary>
    public static void Recreate(Activity? parent, string? json)
    {
        if (parent is null || json is null) return;
        ChildSpan? span;
        try { span = JsonSerializer.Deserialize<ChildSpan>(json); } catch (JsonException) { return; }
        if (span?.Name is null) return;
        using var activity = Worker.Activities.StartActivity(Trim(span.Name, MaxName), ActivityKind.Internal, parent.Context, startTime: span.StartUtc);
        if (activity is null) return;
        foreach (var tag in (span.Tags ?? []).Where(t => Allowed(t.Key) && t.Value is not null).Take(MaxTags)) activity.SetTag(tag.Key, Trim(tag.Value, MaxValue));
        if (span.Status == nameof(ActivityStatusCode.Error)) activity.SetStatus(ActivityStatusCode.Error);
        activity.SetEndTime(span.StartUtc.ToUniversalTime() + TimeSpan.FromMilliseconds(Math.Clamp(span.DurationMs, 0, TimeSpan.FromDays(1).TotalMilliseconds)));
    }
}
