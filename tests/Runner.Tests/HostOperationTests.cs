using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Engine.Packaging;
using Xunit;
namespace Runner.Tests;

public sealed class HostOperationTests : IAsyncLifetime
{
    private sealed class Echo : IHostOperation
    {
        public string Name => "test.echo";
        public HostCall? Last;
        public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct) { Last = call; return Task.FromResult(requestJson); }
    }
    private sealed class Size : IHostOperation
    {
        public string Name => "test.size";
        public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct) => Task.FromResult($$"""{"bytes":{{requestJson.Length}}}""");
    }
    private sealed class Named(string name) : IHostOperation
    {
        public string Name => name;
        public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct) => Task.FromResult("{}");
    }
    private sealed class Factory(DbContextOptions<RunnerDb> options) : IDbContextFactory<RunnerDb> { public RunnerDb CreateDbContext() => new(options); }
    private Factory factory = null!;
    private JobStore store = null!;

    public async Task InitializeAsync()
    {
        factory = new Factory(new DbContextOptionsBuilder<RunnerDb>().UseSqlite($"Data Source={Path.GetTempPath()}runner-host-{Guid.NewGuid():N}.db").Options);
        store = new JobStore(factory);
        await using var db = factory.CreateDbContext(); await db.Database.EnsureCreatedAsync();
    }
    public async Task DisposeAsync() { await using var db = factory.CreateDbContext(); await db.Database.EnsureDeletedAsync(); }

    private async Task<Job> Claimed()
    {
        await using (var db = factory.CreateDbContext()) { db.Add(new Job { Type = "test", AvailableUtc = DateTime.UtcNow.AddSeconds(-1) }); await db.SaveChangesAsync(); }
        return (await store.ClaimAsync("w", DateTime.UtcNow, TimeSpan.FromSeconds(30), default))!;
    }

    [Fact] public async Task Host_call_reaches_registered_operation_in_process()
    {
        var echo = new Echo();
        var job = await Claimed();
        var context = JobContexts.Create(job, store, new HostOperationRegistry([echo]), _ => { });
        Assert.Equal("""{"a":1}""", await context.InvokeHostAsync!("test.echo", """{"a":1}""", default));
        Assert.Equal(job.LeaseToken, echo.Last!.Job.LeaseToken);
        var unknown = await Assert.ThrowsAsync<JobExecutionException>(() => context.InvokeHostAsync!("test.missing", "{}", default));
        Assert.Equal("host_operation_unknown", unknown.Code);
    }

    [Fact] public async Task Host_call_over_limit_fails_with_stable_code()
    {
        var context = JobContexts.Create(await Claimed(), store, new HostOperationRegistry([new Echo()]), _ => { });
        var big = "\"" + new string('x', 1100 * 1024) + "\"";
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => context.InvokeHostAsync!("test.echo", big, default));
        Assert.Equal("host_payload_limit", error.Code);
    }

    [Fact] public async Task Host_call_round_trips_through_process_mode_child()
    {
        var host = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Runner.Host/bin/Release/net11.0/Runner.Host.dll"));
        Assert.True(File.Exists(host), $"Build Runner.Host first: {host}");
        var fixture = Path.Combine(AppContext.BaseDirectory, "package-fixture");
        var executor = new IsolatedExecutor(Options.Create(new ExecutionOptions { ExecutorAssembly = host }), Options.Create(new OperationOptions()));
        var echo = new Echo();
        var job = await Claimed();
        string? result = null;
        var context = JobContexts.Create(job, store, new HostOperationRegistry([echo]), json => result = json) with { Payload = """{"hostOp":"test.echo","request":{"n":7}}""" };
        await executor.ExecuteAsync(context, fixture, new PackageInfo("host.echo", "1.0.0", "Runner.SamplePlugin.dll", "Runner.SamplePlugin.EchoPlugin", "", DateTime.UtcNow), null, default);
        Assert.Equal("""{"n":7}""", result);
        Assert.Equal(job.LeaseToken, echo.Last!.Job.LeaseToken);

        var failing = JobContexts.Create(job, store, new HostOperationRegistry([echo]), _ => { }) with { Payload = """{"hostOp":"test.missing","request":{}}""" };
        var error = await Assert.ThrowsAsync<JobExecutionException>(() =>
            executor.ExecuteAsync(failing, fixture, new PackageInfo("host.echo", "1.0.0", "Runner.SamplePlugin.dll", "Runner.SamplePlugin.EchoPlugin", "", DateTime.UtcNow), null, default));
        Assert.Equal("host_operation_unknown", error.Code);
    }

    [Fact] public async Task Process_mode_spans_join_the_parent_trace()
    {
        var (executor, fixture) = Child();
        var stopped = new System.Collections.Concurrent.ConcurrentQueue<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == "Runner",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Enqueue
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var job = await Claimed();
        var context = JobContexts.Create(job, store, new HostOperationRegistry([new Echo()]), _ => { }) with { Payload = """{"hostOp":"test.echo","request":{"secret":"s3"}}""" };
        System.Diagnostics.Activity root;
        using (root = Worker.Activities.StartActivity("job.execute")!)
            await executor.ExecuteAsync(context, fixture, Sample, null, default);
        var children = stopped.Where(a => a.TraceId == root.TraceId && a != root).ToList();
        var child = Assert.Single(children, a => a.DisplayName == "job.child");
        var call = Assert.Single(children, a => a.DisplayName == "host.call");
        Assert.All(children, a => Assert.Equal(root.SpanId, a.ParentSpanId)); // recreated under job.execute
        Assert.Equal("test.echo", call.GetTagItem("runner.host.operation"));
        Assert.Equal("succeeded", child.GetTagItem("runner.outcome"));
        Assert.True(child.StartTimeUtc >= root.StartTimeUtc && child.Duration > TimeSpan.Zero);
        Assert.DoesNotContain(children.SelectMany(a => a.TagObjects), t => t.Value?.ToString()?.Contains("s3") == true); // no payloads
    }

    private static (IsolatedExecutor Executor, string Fixture) Child()
    {
        var host = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Runner.Host/bin/Release/net11.0/Runner.Host.dll"));
        return (new IsolatedExecutor(Options.Create(new ExecutionOptions { ExecutorAssembly = host }), Options.Create(new OperationOptions())),
            Path.Combine(AppContext.BaseDirectory, "package-fixture"));
    }
    private static readonly PackageInfo Sample = new("host.echo", "1.0.0", "Runner.SamplePlugin.dll", "Runner.SamplePlugin.EchoPlugin", "", DateTime.UtcNow);

    [Fact] public void Host_request_within_the_payload_limit_fits_one_protocol_line()
    {
        // The worst valid request: a JSON string of escaped quotes just under the 1 MiB host payload limit.
        var request = "{\"s\":\"" + string.Concat(Enumerable.Repeat("\\\"", (HostOperationRegistry.MaxPayloadBytes - 16) / 2)) + "\"}";
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(request) <= HostOperationRegistry.MaxPayloadBytes);
        var line = HostCallProtocol.Frame(Guid.NewGuid().ToString("N"), new ChildMessage("host", request, null, 1, "dbqueue.send"));
        Assert.True(line.Length <= HostCallProtocol.MaxLineChars, $"line is {line.Length} chars");
    }

    [Fact] public async Task Sample_plugin_does_not_forward_module_operations()
    {
        var (executor, fixture) = Child();
        var context = JobContexts.Create(await Claimed(), store, new HostOperationRegistry([new Named("dbqueue.receive")]), _ => { }) with
            { Payload = """{"hostOp":"dbqueue.receive","request":{"queue":"orders"}}""" };
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => executor.ExecuteAsync(context, fixture, Sample, null, default));
        Assert.Equal("host_operation_not_allowed", error.Code);
    }

    [Theory]
    [InlineData("dbqueue_lock_lost", "dbqueue_lock_lost")]
    [InlineData("orders.rejected-2", "orders.rejected-2")]
    [InlineData("failed: Server=db;Password=secret", "handler_failed")]
    [InlineData("", "handler_failed")]
    [InlineData("UPPER", "handler_failed")]
    public void Plugin_error_codes_are_stored_only_when_they_are_identifiers(string code, string stored) => Assert.Equal(stored, ErrorCodes.Safe(code));
}
