using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed class ChildSpansTests
{
    private static readonly ActivitySource Plugin = new("Company.Plugin");

    private static async Task<List<ChildSpan>> Run(Action body)
    {
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        var sent = new List<ChildSpan>();
        using var spans = new ChildSpans($"00-{parent.TraceId}-{parent.SpanId}-01");
        body();
        await spans.FlushAsync(m => { sent.Add(JsonSerializer.Deserialize<ChildSpan>(m.Data!)!); return Task.CompletedTask; }, "succeeded");
        return sent;
    }

    [Fact] public async Task Job_child_span_is_sent_when_plugin_spans_reach_the_limit()
    {
        var sent = await Run(() => { for (var i = 0; i < ChildSpans.MaxSpans + 50; i++) Plugin.StartActivity("work")?.Dispose(); });
        Assert.Equal(ChildSpans.MaxSpans, sent.Count);
        Assert.Single(sent, s => s.Name == "job.child");
    }

    [Fact] public async Task Plugin_span_names_are_replaced_by_their_source_name()
    {
        var sent = await Run(() => Plugin.StartActivity("SELECT * FROM users WHERE email = 'a@example.com'")?.Dispose());
        Assert.Equal(["Company.Plugin", "job.child"], sent.Select(s => s.Name).Order());
    }

    [Fact] public async Task Renamed_runner_spans_do_not_keep_the_new_name()
    {
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        var sent = new List<ChildSpan>();
        using (var spans = new ChildSpans($"00-{parent.TraceId}-{parent.SpanId}-01"))
        {
            using (var call = spans.HostCall("dbqueue.send")!) call.DisplayName = "order-123"; // plugin code renamed Activity.Current
            await spans.FlushAsync(m => { sent.Add(JsonSerializer.Deserialize<ChildSpan>(m.Data!)!); return Task.CompletedTask; }, "succeeded");
        }
        Assert.Equal(["host.call", "job.child"], sent.Select(s => s.Name).Order());
    }

    [Fact] public void Parent_replaces_names_outside_the_safe_pattern()
    {
        using var root = new Activity("job.execute").SetIdFormat(ActivityIdFormat.W3C).Start();
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Runner",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        ChildSpans.Recreate(root, JsonSerializer.Serialize(new ChildSpan("token=abc secret", DateTime.UtcNow, 1, "Ok", [])));
        Assert.Equal("child.span", Assert.Single(stopped, a => a.TraceId == root.TraceId).DisplayName);
    }
}
