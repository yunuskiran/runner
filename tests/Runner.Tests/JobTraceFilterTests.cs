using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Runner.Host;
using Xunit;
namespace Runner.Tests;

public sealed class JobTraceFilterTests : IDisposable
{
    private readonly ActivitySource source = new("Runner.FilterTest." + Guid.NewGuid().ToString("N"));
    private readonly Collector<Activity> exported = new(a => a.DisplayName);
    private JobTraceFilter? filter;
    private TracerProvider? provider;

    private void Start(JobTraceOptions? options = null)
    {
        filter = new JobTraceFilter(options ?? new JobTraceOptions(), exported);
        provider = Sdk.CreateTracerProviderBuilder().ConfigureResource(r => r.AddService("runner-test")).AddSource(source.Name)
            .SetSampler(new AlwaysOnSampler()).AddProcessor(filter).Build();
    }

    public void Dispose() { provider?.Dispose(); source.Dispose(); }

    private string[] Names() { filter!.ForceFlush(); return [.. exported.Names]; }

    private void Job(string outcome, int steps = 1, string type = "echo", TimeSpan? age = null)
    {
        using var root = source.StartActivity("job.execute")!;
        if (age is { } a) root.SetStartTime(DateTime.UtcNow - a);
        root.SetTag("runner.job.type", type);
        for (var i = 0; i < steps; i++) source.StartActivity($"step{i}")!.Stop();
        root.SetTag("runner.outcome", outcome);
    }

    [Fact] public void Exported_spans_carry_the_provider_resource()
    {
        Start();
        Job("handler_failed");
        Names();
        Assert.Equal("runner-test", exported.Service); // App Insights role name comes from service.name
    }

    [Fact] public void Successful_fast_job_trace_is_dropped()
    {
        Start();
        Job("succeeded", steps: 3);
        Assert.Empty(Names());
        Assert.Equal(0, filter!.BufferedJobs);
    }

    [Fact] public void Failed_job_trace_is_exported_with_all_spans()
    {
        Start();
        Job("handler_failed", steps: 3);
        Assert.Equal(["step0", "step1", "step2", "job.execute"], Names());
        Assert.Equal(0, filter!.BufferedJobs);
    }

    [Fact] public void Slow_job_trace_is_exported()
    {
        Start(new JobTraceOptions { SlowJobSecondsByType = { ["report"] = 120 } });
        Job("succeeded", type: "echo", age: TimeSpan.FromSeconds(31));      // default threshold 30 s
        Job("succeeded", type: "report", age: TimeSpan.FromSeconds(60));    // under its own 120 s threshold
        Job("succeeded", type: "report", age: TimeSpan.FromSeconds(121));
        Assert.Equal(["step0", "job.execute", "step0", "job.execute"], Names());
    }

    [Fact] public void Buffer_caps_drop_spans_instead_of_growing()
    {
        Start(new JobTraceOptions { MaxSpansPerJob = 3, MaxBufferedJobs = 2 });
        Job("handler_failed", steps: 10); // only the first three steps are kept
        Assert.Equal(["step0", "step1", "step2", "job.execute"], Names());
        Names(); exported.Names.Clear();

        // Two jobs fill the buffer; a third, concurrent job keeps only its root.
        var roots = Enumerable.Range(0, 3).Select(i =>
        {
            Activity.Current = null;
            var root = source.StartActivity("job.execute")!;
            source.StartActivity($"child{i}")!.Stop();
            return root;
        }).ToList();
        Assert.Equal(2, filter!.BufferedJobs);
        foreach (var root in roots) { Activity.Current = root; root.SetTag("runner.outcome", "handler_failed"); root.Stop(); }
        Assert.Equal(["child0", "job.execute", "child1", "job.execute", "job.execute"], Names());
        Assert.Equal(0, filter.BufferedJobs);
    }

    [Fact] public void Buffer_cap_holds_under_concurrent_jobs()
    {
        Start(new JobTraceOptions { MaxBufferedJobs = 4 });
        const int threads = 32;
        for (var round = 0; round < 50; round++)
        {
            using var ready = new Barrier(threads);
            var roots = new Activity[threads];
            var workers = Enumerable.Range(0, threads).Select(i => new Thread(() =>
            {
                roots[i] = source.StartActivity("job.execute")!;
                var child = source.StartActivity("child")!;
                ready.SignalAndWait();
                child.Stop();
            })).ToList();
            workers.ForEach(t => t.Start()); workers.ForEach(t => t.Join());
            Assert.True(filter!.BufferedJobs <= 4, $"round {round}: {filter.BufferedJobs} jobs buffered over a cap of 4");
            foreach (var root in roots) { Activity.Current = root; root.SetTag("runner.outcome", "succeeded"); root.Stop(); }
            Assert.Equal(0, filter.BufferedJobs);
        }
    }

    [Fact] public void Spans_ending_with_their_root_leave_nothing_buffered()
    {
        Start();
        for (var round = 0; round < 3000; round++)
        {
            Activity.Current = null;
            var root = source.StartActivity("job.execute")!;
            var child = source.StartActivity("child")!;
            Activity.Current = null;
            using var ready = new Barrier(2);
            var ending = new Thread(() => { ready.SignalAndWait(); child.Stop(); });
            ending.Start();
            ready.SignalAndWait();
            root.SetTag("runner.outcome", "succeeded"); root.Stop();
            ending.Join();
        }
        Assert.Equal(0, filter!.BufferedJobs); // a span racing its root's end must not leave an entry behind
    }

    [Fact] public void Job_span_tags_carry_ids_type_attempt_and_outcome()
    {
        var job = new Runner.Engine.Job { Id = Guid.NewGuid(), Type = "echo", Attempts = 2, Payload = "{}" };
        using var failed = new Activity(JobTraceFilter.RootName).Start();
        Runner.Engine.JobTelemetry.Begin(failed, job);
        Runner.Engine.JobTelemetry.End(failed, "handler_failed");
        Assert.Equal((job.Id.ToString(), "echo", 2), ((string)failed.GetTagItem("runner.job.id")!, (string)failed.GetTagItem("runner.job.type")!, (int)failed.GetTagItem("runner.job.attempt")!));
        Assert.Equal(("handler_failed", "handler_failed", ActivityStatusCode.Error), (failed.GetTagItem("runner.outcome"), failed.GetTagItem("runner.error_code"), failed.Status));
        using var succeeded = new Activity(JobTraceFilter.RootName).Start();
        Runner.Engine.JobTelemetry.End(succeeded, "succeeded");
        Assert.Equal(("succeeded", null, ActivityStatusCode.Unset), (succeeded.GetTagItem("runner.outcome"), succeeded.GetTagItem("runner.error_code"), succeeded.Status));
        Assert.DoesNotContain(failed.TagObjects, t => t.Key.Contains("payload")); // ids, type, attempt and codes only
    }
}
