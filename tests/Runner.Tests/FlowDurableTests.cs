using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

/// <summary>One flow run whose checkpoints survive between attempts, with a clock the test moves.</summary>
internal sealed class FlowBench : HttpMessageHandler, IHttpClientFactory
{
    private sealed class Time : TimeProvider { public DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero); public override DateTimeOffset GetUtcNow() => Now; }
    private readonly Time time = new();
    public readonly Guid JobId = Guid.NewGuid();
    public readonly Dictionary<string, string> Saved = [];
    public readonly List<string> Calls = [], Logs = [];
    /// <summary>Path → status codes to answer in order; afterwards 200.</summary>
    public readonly Dictionary<string, Queue<int>> Status = [];
    public Func<string, CancellationToken, Task>? OnCall;
    public DateTime Now => time.Now.UtcDateTime;
    public void Advance(double seconds) => time.Now = time.Now.AddSeconds(seconds);
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        int status;
        lock (Calls) { Calls.Add(path); status = Status.TryGetValue(path, out var queue) && queue.Count > 0 ? queue.Dequeue() : 200; }
        if (OnCall is not null) await OnCall(path, ct);
        return new((HttpStatusCode)status) { Content = new StringContent($$"""{"path":"{{path}}","n":{{Calls.Count}}}""", Encoding.UTF8, "application/json") };
    }
    public int Count(string path) { lock (Calls) return Calls.Count(x => x == path); }

    public Task<JsonObject> Run(string flow, string? input = null, FlowSignals? signals = null, FlowLauncher? launcher = null, Guid? job = null, int depth = 0)
    {
        var clock = new ClusterClock(null!, time);
        var options = Options.Create(new FlowOptions { Http = { ["api"] = new HttpConnection { BaseUrl = "https://api.example.com/" } } });
        var runner = new FlowRunner(new FlowConnectors(this, options, new FakeMail()), new DatabaseCommands(Options.Create(new OperationOptions())), signals, launcher, clock);
        var context = new JobContext(job ?? JobId, "{}", 1)
        {
            LoadCheckpointsAsync = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Saved)),
            SaveCheckpointAsync = (key, value, _) => { lock (Saved) Saved.TryAdd(key, value); return Task.CompletedTask; },
            WriteLogAsync = (_, message, _) => { lock (Logs) Logs.Add(message); return Task.CompletedTask; }
        };
        return runner.RunAsync(FlowParser.Parse(flow), input is null ? null : JsonNode.Parse(input), context, default, depth);
    }
    public async Task<DateTime> Suspended(string flow, string? input = null, FlowSignals? signals = null, FlowLauncher? launcher = null, Guid? job = null) =>
        (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow, input, signals, launcher, job))).ResumeAtUtc;
    public async Task<string> Fails(string flow, string? input = null, FlowSignals? signals = null, FlowLauncher? launcher = null, Guid? job = null, int depth = 0) =>
        (await Assert.ThrowsAsync<JobExecutionException>(() => Run(flow, input, signals, launcher, job, depth))).Code;
    public static string Http(string name, string extra = "") => $$"""{"name":"{{name}}","type":"http","connection":"api","path":"/{{name}}"{{extra}}}""";
    public static string Flow(params string[] actions) => $$"""{"actions":[{{string.Join(",", actions)}}]}""";
    public static string Invalid(params string[] actions) => Assert.Throws<FlowValidationException>(() => FlowParser.Parse(Flow(actions))).Message;
}

public sealed class FlowDurableTests
{
    private readonly FlowBench bench = new();
    private static string Http(string name, string extra = "") => FlowBench.Http(name, extra);
    private static string Flow(params string[] actions) => FlowBench.Flow(actions);
    private static string Delay(string name, int seconds) => $$"""{"name":"{{name}}","type":"delay","seconds":{{seconds}}}""";
    private static string Fail(string name, string code) => $$"""{"name":"{{name}}","type":"fail","code":"{{code}}"}""";

    [Fact] public async Task Delay_suspends_then_completes_on_resume()
    {
        var flow = Flow(Http("a"), Delay("wait", 60), Http("b"));
        Assert.Equal(bench.Now.AddSeconds(60), await bench.Suspended(flow)); Assert.Contains("wait", bench.Saved.Keys);
        bench.Advance(61); await bench.Run(flow);
        Assert.Equal(["/a", "/b"], bench.Calls);
    }

    [Fact] public async Task Delay_woken_early_suspends_again()
    {
        var flow = Flow(Delay("wait", 60)); var until = await bench.Suspended(flow);
        bench.Advance(10); Assert.Equal(until, await bench.Suspended(flow));
    }

    [Fact] public async Task Delay_until_expression()
    {
        const string flow = """{"actions":[{"name":"d","type":"delay","until":"{{input.at}}"}]}""";
        Assert.Equal(new DateTime(2026, 5, 2, 7, 30, 0, DateTimeKind.Utc), await bench.Suspended(flow, """{"at":"2026-05-02T09:30:00+02:00"}"""));
        await new FlowBench().Run(flow, """{"at":"2020-01-01"}""");
        Assert.Equal("flow_delay_invalid", await new FlowBench().Fails(flow, """{"at":"soon"}"""));
        Assert.Equal("flow_delay_too_long", await new FlowBench().Fails(flow, """{"at":"2027-01-01"}"""));
    }

    [Fact] public void Delay_validation()
    {
        Assert.Contains("'seconds'", FlowBench.Invalid(Delay("d", 0))); Assert.Contains("'seconds'", FlowBench.Invalid(Delay("d", 2678401)));
        Assert.Contains("either", FlowBench.Invalid("""{"name":"d","type":"delay"}"""));
        Assert.Contains("need checkpoints", Assert.Throws<FlowValidationException>(() => FlowParser.Parse($$"""{"checkpoints":false,"actions":[{{Delay("d", 5)}}]}""")).Message);
        Assert.Contains("dbqueue receive", FlowBench.Invalid("""{"name":"r","type":"dbqueue","operation":"receive","queue":"q"}""", Delay("d", 5)));
        Assert.Contains("wrong JSON type", FlowBench.Invalid("""{"name":5,"type":"delay"}"""));
    }

    [Fact] public async Task Retry_short_backoff_retries_in_process()
    {
        bench.Status["/a"] = new([500, 503]);
        await bench.Run(Flow(Http("a", ""","retry":{"count":3,"interval":1}""")));
        Assert.Equal(3, bench.Calls.Count);
    }

    [Fact] public async Task Retry_long_backoff_suspends_and_keeps_its_count()
    {
        bench.Status["/a"] = new([500, 500, 500, 500, 500]);
        var flow = Flow(Http("a", ""","retry":{"count":2,"interval":120}"""));
        Assert.InRange((await bench.Suspended(flow) - bench.Now).TotalSeconds, 108, 132);
        await bench.Suspended(flow); Assert.Single(bench.Calls); // Woken early: no call.
        bench.Advance(133); await bench.Suspended(flow); Assert.Equal(2, bench.Calls.Count);
        bench.Advance(133); Assert.Equal("http_status_500", await bench.Fails(flow)); Assert.Equal(3, bench.Calls.Count);
        await bench.Suspended(flow); Assert.Equal(4, bench.Calls.Count); // A new job attempt starts its own retries.
    }

    [Fact] public void Retry_exponential_caps_at_maxInterval()
    {
        var retry = new FlowRetry(6, 10, true, 100);
        Assert.Equal([10, 20, 40, 80, 100, 100], Enumerable.Range(1, 6).Select(retry.Seconds)); Assert.True(retry.Suspends);
        Assert.False(new FlowRetry(3, 5, true, 3600).Suspends);
    }

    [Fact] public void Retry_validation()
    {
        foreach (var bad in new[] { """{"count":0}""", """{"count":11}""", """{"interval":0}""", """{"type":"linear"}""", "5" }) Assert.Contains("'retry'", FlowBench.Invalid(Http("a", $",\"retry\":{bad}")));
        Assert.Contains("'retry' works on", FlowBench.Invalid("""{"name":"c","type":"compose","value":1,"retry":{"count":1}}"""));
    }

    private static string Scope(string body, string handler = "", string cleanup = "") =>
        $$"""{"name":"s","type":"scope","actions":[{{body}}]{{(handler.Length > 0 ? $",\"catch\":[{handler}]" : "")}}{{(cleanup.Length > 0 ? $",\"finally\":[{cleanup}]" : "")}}}""";

    [Fact] public async Task Scope_catch_sees_error_and_finally_always_runs()
    {
        bench.Status["/a"] = new([404]);
        var result = await bench.Run($$$$"""{"actions":[{{{{Scope(Http("a"), """{"name":"c","type":"compose","value":"{{error.code}}/{{error.action}}"}""", Http("f"))}}}}],"output":{"c":"{{actions.c}}","s":"{{actions.s.status}}"}}""");
        Assert.Equal("""{"c":"http_status_404/a","s":"Failed"}""", result["output"]!.ToJsonString()); Assert.Equal(["/a", "/f"], bench.Calls);
        var ok = new FlowBench(); await ok.Run(Flow(Scope(Http("a"), Http("c"), Http("f")))); Assert.Equal(["/a", "/f"], ok.Calls);
        var uncaught = new FlowBench(); uncaught.Status["/a"] = new([500]);
        Assert.Equal("http_status_500", await uncaught.Fails(Flow(Scope(Http("a"), cleanup: Http("f")), Http("z")))); Assert.Equal(["/a", "/f"], uncaught.Calls);
    }

    [Fact] public async Task Scope_fail_in_catch_rethrows() =>
        Assert.Equal("flow_fail_second", await bench.Fails(Flow(Scope(Fail("x", "first"), Fail("y", "second"), Http("f")))));

    [Fact] public async Task Scope_does_not_catch_cancellation_or_suspend()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bench.RunCancelled(Flow(Scope(Http("a"), Http("c")))));
        var other = new FlowBench(); await other.Suspended(Flow(Scope(Delay("d", 60), Http("c"), Http("f")))); Assert.Empty(other.Calls);
    }

    [Fact] public async Task Scope_that_waits_in_catch_does_not_run_its_body_again()
    {
        bench.Status["/b"] = new([500]);
        var flow = Flow(Scope(Http("a") + "," + Http("b") + "," + Http("never"), Delay("d", 60) + "," + Http("c"), Delay("e", 60) + "," + Http("f")), Http("z"));
        await bench.Suspended(flow); bench.Advance(61); await bench.Suspended(flow); bench.Advance(61); await bench.Run(flow);
        Assert.Equal(["/a", "/b", "/c", "/f", "/z"], bench.Calls); // /b failed once and stayed failed, although it would succeed now.
    }

    [Fact] public async Task Scope_handled_in_an_earlier_attempt_stays_handled_and_an_unhandled_one_runs_again()
    {
        bench.Status["/b"] = new([500]); bench.Status["/z"] = new([500]);
        var flow = Flow(Scope(Http("b"), Http("c")), Http("z"));
        Assert.Equal("http_status_500", await bench.Fails(flow)); await bench.Run(flow); Assert.Equal(["/b", "/c", "/z", "/z"], bench.Calls);
        var retried = new FlowBench(); retried.Status["/b"] = new([500]); var open = Flow(Scope(Http("b"), cleanup: Http("f")));
        await retried.Fails(open); await retried.Run(open); Assert.Equal(["/b", "/f", "/b"], retried.Calls);
    }

    [Fact] public async Task Switch_runs_matching_case_or_default()
    {
        var flow = $$$$"""{"actions":[{"name":"s","type":"switch","on":"{{input.v}}","cases":[{"value":"x","actions":[{{{{Http("a")}}}}]},{"value":2,"actions":[{{{{Http("b")}}}}]}],"default":[{{{{Http("c")}}}}]}]}""";
        foreach (var (value, path) in new[] { ("\"x\"", "/a"), ("2", "/b"), ("2.0", "/b"), ("\"y\"", "/c"), ("null", "/c") })
        { var b = new FlowBench(); await b.Run(flow, $$"""{"v":{{value}}}"""); Assert.Equal([path], b.Calls); }
    }

    [Fact] public void Control_step_validation()
    {
        string Switch(int n) => $$"""{"name":"s","type":"switch","on":1,"cases":[{{string.Join(",", Enumerable.Range(0, n).Select(_ => """{"value":1,"actions":[]}"""))}}]}""";
        FlowParser.Parse(Flow(Switch(20))); Assert.Contains("at most 20 cases", FlowBench.Invalid(Switch(21))); Assert.Contains("'cases'", FlowBench.Invalid(Switch(0)));
        string Parallel(int n) => $$"""{"name":"p","type":"parallel","branches":[{{string.Join(",", Enumerable.Range(0, n).Select(i => $$"""{"actions":[{{Fail("f" + i, "x")}}]}"""))}}]}""";
        FlowParser.Parse(Flow(Parallel(10))); Assert.Contains("2–10", FlowBench.Invalid(Parallel(1))); Assert.Contains("at most 10 branches", FlowBench.Invalid(Parallel(11)));
        Assert.Contains("'catch' or 'finally'", FlowBench.Invalid(Scope(Http("a"))));
        Assert.Contains("may nest actions", FlowBench.Invalid(Http("a", ""","catch":[{"name":"x","type":"fail","code":"y"}]""")));
        Assert.Contains("does not use 'else'", FlowBench.Invalid(Scope(Http("a"), Http("b")).Replace("\"catch\"", "\"else\":[" + Http("q") + "],\"catch\"")));
        Assert.Contains("unique", FlowBench.Invalid(Scope(Http("a"), Http("a"))));
    }

    private static string Parallel(params string[] branches) => $$"""{"name":"p","type":"parallel","branches":[{{string.Join(",", branches.Select(x => $$"""{"actions":[{{x}}]}"""))}}]}""";

    [Fact] public async Task Parallel_runs_branches_concurrently()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var count = 0;
        bench.OnCall = async (_, _) => { if (Interlocked.Increment(ref count) == 2) arrived.SetResult(); await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var result = await bench.Run($$$$"""{"actions":[{{{{Parallel(Http("a"), Http("b"))}}}}],"output":"{{actions.a.body.path}}{{actions.b.body.path}}"}""");
        Assert.Equal("/a/b", result["output"]!.GetValue<string>());
    }

    [Fact] public async Task Parallel_suspends_until_earliest_branch()
    {
        var flow = Flow(Parallel(Delay("d1", 60) + "," + Http("a"), Delay("d2", 30) + "," + Http("b"), Http("c")), Http("z")); var start = bench.Now;
        Assert.Equal(start.AddSeconds(30), await bench.Suspended(flow)); Assert.Equal(["/c"], bench.Calls);
        bench.Advance(31); Assert.Equal(start.AddSeconds(60), await bench.Suspended(flow));
        bench.Advance(30); await bench.Run(flow); Assert.Equal(["/c", "/b", "/a", "/z"], bench.Calls);
    }

    [Fact] public async Task Parallel_failure_wins_over_suspend_and_stops_siblings()
    {
        var flow = Flow(Parallel(Delay("d", 60), Http("slow") + "," + Http("after"), Fail("f", "bad")));
        bench.OnCall = (path, ct) => path == "/slow" ? Task.Delay(TimeSpan.FromSeconds(30), ct) : Task.CompletedTask;
        Assert.Equal("flow_fail_bad", await bench.Fails(flow)); Assert.Equal(0, bench.Count("/after"));
    }

    [Fact] public async Task Foreach_with_concurrency_lets_other_items_run_while_one_waits()
    {
        var flow = $$$$"""{"actions":[{"name":"e","type":"foreach","items":"{{input.x}}","concurrency":2,"actions":[{{{{Delay("d", 60)}}}},{"name":"h","type":"http","connection":"api","path":"/{{item}}"}]}]}""";
        await bench.Suspended(flow, """{"x":[1,2,3,4,5]}"""); Assert.Equal(5, bench.Saved.Count); bench.Advance(61);
        await bench.Run(flow, """{"x":[1,2,3,4,5]}"""); Assert.Equal(5, bench.Calls.Distinct().Count()); Assert.Equal(5, bench.Calls.Count);
    }

    private static string Var(string name, string op, string variable, string? value = null) => $$"""{"name":"{{name}}","type":"variable","op":"{{op}}","variable":"{{variable}}"{{(value is null ? "" : ",\"value\":" + value)}}}""";

    [Fact] public async Task Variables_replay_after_suspend_without_doubling()
    {
        var flow = $$$$"""{"actions":[{{{{Var("i", "init", "n", "1")}}}},{{{{Var("l", "init", "list", "[]")}}}},{{{{Var("inc", "increment", "n")}}}},{{{{Delay("d", 60)}}}},{{{{Var("add", "increment", "n", "2.5")}}}},{{{{Var("ap", "append", "list", "\"{{variables.n}}\"")}}}},{{{{Var("st", "set", "last", "0").Replace("set", "init")}}}}],"output":"{{variables.list}}"}""";
        await bench.Suspended(flow); bench.Advance(61); Assert.Equal("[4.5]", (await bench.Run(flow))["output"]!.ToJsonString());
    }

    [Fact] public async Task Variables_rules_and_limits()
    {
        Assert.Contains("cannot be written inside parallel", FlowBench.Invalid(Parallel(Var("a", "set", "x", "1"), Http("b"))));
        FlowParser.Parse(Flow($$"""{"name":"e","type":"foreach","items":"x","actions":[{{Var("a", "increment", "x")}}]}"""));
        Assert.Contains("cannot be written", FlowBench.Invalid($$"""{"name":"e","type":"foreach","items":"x","concurrency":2,"actions":[{{Var("a", "increment", "x")}}]}"""));
        Assert.Equal("flow_expression_invalid", await bench.Fails(Flow(Var("a", "set", "x", "1"))));
        Assert.Equal("flow_expression_invalid", await bench.Fails(Flow(Var("a", "init", "x", "\"t\""), Var("b", "increment", "x"))));
        Assert.Equal("flow_variables_too_large", await bench.Fails(Flow([.. Enumerable.Range(0, 51).Select(i => Var("a" + i, "init", "v" + i, "1"))])));
        Assert.Equal("flow_variables_too_large", await bench.Fails(Flow(Var("a", "init", "x", "\"" + new string('x', 65536) + "\""))));
    }

    [Fact] public void Wait_and_child_validation()
    {
        string Wait(string name, string signals) => $$"""{"name":"{{name}}","type":"wait","signals":{{signals}}}""";
        FlowParser.Parse(Flow("""{"name":"w","type":"wait","signal":"go"}"""));
        Assert.Contains("already awaited", FlowBench.Invalid(Wait("a", "[\"go\"]"), Wait("b", "[\"go\"]"))); Assert.Contains("identifiers", FlowBench.Invalid(Wait("a", "[]")));
        Assert.Contains("identifiers", FlowBench.Invalid(Wait("a", "[\"a b\"]")));
        Assert.Contains("inside foreach", FlowBench.Invalid($$"""{"name":"e","type":"foreach","items":"x","actions":[{{Wait("a", "[\"go\"]")}}]}"""));
        Assert.Contains("pin a registered", FlowBench.Invalid("""{"name":"c","type":"flow","flow":"x"}"""));
    }

    // ---- Signed webhooks ----
    private const string Secret = "0123456789abcdef0123456789abcdef";
    [Fact] public void Webhook_signature_rules()
    {
        var body = "{\"a\":1}"u8.ToArray(); var now = bench.Now; var t = new DateTimeOffset(now).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var v1 = FlowWebhooks.Sign(Secret, t, body);
        Assert.Equal(v1, FlowWebhooks.Verify(Secret, $"t={t},v1={v1}", body, now)); Assert.Equal(v1, FlowWebhooks.Verify(Secret, $"v1={v1.ToUpperInvariant()}, t={t}", body, now.AddSeconds(300)));
        foreach (var (header, at) in new[] { ($"t={t},v1={v1}", now.AddSeconds(301)), ($"t={t},v1={v1}", now.AddSeconds(-301)), ($"t={t},v1={new string('0', 64)}", now), ($"t={long.Parse(t) + 1},v1={v1}", now), ($"v1={v1}", now), ("", now), (null!, now) })
            Assert.Null(FlowWebhooks.Verify(Secret, header, body, at));
        Assert.Null(FlowWebhooks.Verify(Secret, $"t={t},v1={v1}", "{\"a\":2}"u8, now)); Assert.Null(FlowWebhooks.Verify(Secret + "x", $"t={t},v1={v1}", body, now));
    }
}

internal static class FlowBenchExtensions
{
    /// <summary>The attempt loses its lease (or times out) during the first call.</summary>
    public static async Task RunCancelled(this FlowBench bench, string flow)
    {
        var context = new JobContext(bench.JobId, "{}", 1) { SaveCheckpointAsync = (_, _, _) => throw new OperationCanceledException("lease lost") };
        var options = Options.Create(new FlowOptions { Http = { ["api"] = new HttpConnection { BaseUrl = "https://api.example.com/" } } });
        await new FlowRunner(new FlowConnectors(bench, options, new FakeMail()), new DatabaseCommands(Options.Create(new OperationOptions()))).RunAsync(FlowParser.Parse(flow), null, context, default);
    }
}

public sealed partial class StoreTests
{
    private async Task AddFlow(string name, string definition, int version = 1)
    { FlowParser.Parse(definition); await using var db = factory.CreateDbContext(); db.Add(new FlowRecord { Name = name, Version = version, DefinitionJson = definition, DefinitionHash = "h" }); await db.SaveChangesAsync(); }

    private FlowLauncher Launcher(int capacity = 100000)
    {
        var options = Options.Create(new FlowOptions { Http = { ["api"] = new HttpConnection { BaseUrl = "https://api.example.com/" } } });
        return new(factory, new FlowPayloadValidator(new FlowConnectors(new FakeApi(), options, new FakeMail()), Options.Create(new OperationOptions())), Options.Create(new RunnerOptions { MaxPendingJobs = capacity }));
    }
    private Task<Job?> ClaimFlow(DateTime at) => store.ClaimAsync("test-worker", at, TimeSpan.FromSeconds(30), default);
    private const string OneStep = """{"actions":[{"name":"c","type":"compose","value":1}]}""";

    [Fact] public async Task Launcher_pins_a_version_respects_capacity_and_is_idempotent()
    {
        await AddFlow("demo", OneStep); var launcher = Launcher(capacity: 2);
        var first = await launcher.EnqueueAsync("demo", 1, new JsonObject { ["a"] = 1 }, "k", null, 5, default);
        Assert.Equal("""{"flow":"demo","version":1,"input":{"a":1}}""", first.Job!.Payload);
        Assert.Equal(first.Job.Id, (await launcher.EnqueueAsync("demo", 1, new JsonObject { ["a"] = 1 }, "k", null, 5, default)).Job!.Id);
        Assert.True((await launcher.EnqueueAsync("demo", 1, new JsonObject { ["a"] = 2 }, "k", null, 5, default)).Conflict);
        Assert.NotNull((await launcher.EnqueueAsync("demo", 1, null, null, null, 5, default)).Job);
        Assert.True((await launcher.EnqueueAsync("demo", 1, null, null, null, 5, default)).Conflict);
        Assert.Equal("Unknown or disabled flow version", (await launcher.EnqueueAsync("demo", 2, null, null, null, 5, default)).Error);
    }

    [Fact] public async Task Webhook_duplicate_delivery_starts_one_run()
    {
        await AddFlow("demo", OneStep); var launcher = Launcher(); var key = FlowWebhooks.Key("orders", new string('a', 64)); Assert.InRange(key.Length, 1, 160);
        var jobs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => launcher.EnqueueAsync("demo", 1, new JsonObject { ["a"] = 1 }, key, null, 5, default)));
        Assert.Single(jobs.Select(x => x.Job!.Id).Distinct()); await using var db = factory.CreateDbContext(); Assert.Equal(1, await db.Jobs.CountAsync());
    }

    [Fact] public async Task Submissions_cannot_pose_as_child_flows()
    {
        await AddFlow("demo", OneStep); await using var db = factory.CreateDbContext();
        var validator = new FlowPayloadValidator(new FlowConnectors(new FakeApi(), Options.Create(new FlowOptions()), new FakeMail()), Options.Create(new OperationOptions()));
        using var forged = System.Text.Json.JsonDocument.Parse("""{"flow":"demo","version":1,"parent":{"jobId":"00000000-0000-0000-0000-000000000001","path":"x","depth":0}}""");
        Assert.Contains("child flows only", await validator.ValidateAsync(FlowJobHandler.JobType, forged.RootElement, db, default));
        using var nothing = System.Text.Json.JsonDocument.Parse("null"); Assert.NotNull(await validator.ValidateAsync(FlowJobHandler.JobType, nothing.RootElement, db, default));
    }

    private const string Approval = """{"actions":[{"name":"ok","type":"wait","signals":["approve","reject"],"timeoutSeconds":3600}],"output":"{{actions.ok.signal}} by {{actions.ok.by}}: {{actions.ok.payload.note}}"}""";
    private async Task<(FlowBench Bench, FlowSignals Signals, Job Job)> StartApproval(string definition = Approval)
    {
        await AddFlow("approval", definition); var launched = await Launcher().EnqueueAsync("approval", 1, null, null, null, 3, default);
        return (new FlowBench(), new FlowSignals(factory), launched.Job!);
    }

    [Fact] public async Task Wait_suspends_and_a_signal_wakes_it()
    {
        var (bench, signals, started) = await StartApproval(); var at = DateTime.UtcNow.AddSeconds(1); at = new(at.Ticks / 10 * 10, DateTimeKind.Utc);
        var job = (await ClaimFlow(at))!; var until = await bench.Suspended(Approval, signals: signals, job: job.Id); Assert.Equal(bench.Now.AddHours(1), until);
        foreach (var (key, value) in bench.Saved) await store.SaveCheckpointAsync(job, key, value, default);
        Assert.True(await store.SuspendAsync(job, at, at.AddHours(1), "ok", default));
        Assert.Equal(["approve", "reject"], Assert.Single((await signals.WaitsAsync(job.Id, default))!).Signals);
        Assert.Equal(FlowSignalResult.UnknownSignal, await signals.SendAsync(job.Id, "aprove", "{}", "x", default));
        Assert.Equal(FlowSignalResult.UnknownRun, await signals.SendAsync(Guid.NewGuid(), "approve", "{}", "x", default));
        Assert.Equal(FlowSignalResult.TooLarge, await signals.SendAsync(job.Id, "approve", "\"" + new string('x', 16 * 1024) + "\"", "x", default));
        Assert.Null(await ClaimFlow(at));
        Assert.Equal(FlowSignalResult.Accepted, await signals.SendAsync(job.Id, "approve", """{"note":"fine"}""", "ops", default));
        Assert.Equal(FlowSignalResult.Duplicate, await signals.SendAsync(job.Id, "approve", "{}", "other", default));
        Assert.Empty((await signals.WaitsAsync(job.Id, default))!);
        var resumed = (await ClaimFlow(DateTime.UtcNow.AddSeconds(2)))!; Assert.Equal((job.Id, 1), (resumed.Id, resumed.Attempts));
        Assert.Equal("approve by ops: fine", (await bench.Run(Approval, signals: signals, job: job.Id))["output"]!.GetValue<string>());
        Assert.True(await store.CompleteAsync(resumed, DateTime.UtcNow.AddSeconds(2), null, default));
        Assert.Equal(FlowSignalResult.Finished, await signals.SendAsync(job.Id, "reject", "{}", "x", default));
    }

    [Fact] public async Task Signal_before_wait_is_consumed_and_does_not_start_a_delayed_run_early()
    {
        var (bench, signals, job) = await StartApproval(); var later = now.AddHours(2);
        await using (var db = factory.CreateDbContext()) await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.AvailableUtc, later));
        Assert.Equal(FlowSignalResult.Accepted, await signals.SendAsync(job.Id, "reject", "{}", "ops", default));
        Assert.Equal(later, (await ReadJob(job.Id)).AvailableUtc);
        Assert.StartsWith("reject by ops", (await bench.Run(Approval, signals: signals, job: job.Id))["output"]!.GetValue<string>());
    }

    [Fact] public async Task Wait_timeout_fails_or_continues()
    {
        var (bench, signals, job) = await StartApproval(); await bench.Suspended(Approval, signals: signals, job: job.Id);
        bench.Advance(3601); Assert.Equal("flow_wait_timeout", await bench.Fails(Approval, signals: signals, job: job.Id));
        const string lenient = """{"actions":[{"name":"ok","type":"wait","signal":"approve","timeoutSeconds":60,"onTimeout":"continue"}],"output":"{{actions.ok.timedOut}}"}""";
        var other = new FlowBench(); await other.Suspended(lenient, signals: signals); other.Advance(61); Assert.True((await other.Run(lenient, signals: signals))["output"]!.GetValue<bool>());
    }

    [Fact] public async Task A_wait_that_was_given_up_is_no_longer_offered_and_refuses_its_signal()
    {
        const string flow = """
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"first","type":"wait","signal":"first","timeoutSeconds":60}],
              "catch":[{"name":"second","type":"wait","signal":"second","timeoutSeconds":3600}]}]}
            """;
        var (bench, signals, started) = await StartApproval(flow); var at = DateTime.UtcNow.AddSeconds(1);
        var job = (await ClaimFlow(at))!;
        async Task Save() { foreach (var (key, value) in bench.Saved) await store.SaveCheckpointAsync(job, key, value, default); }
        await bench.Suspended(flow, signals: signals, job: started.Id); await Save();
        Assert.Equal("guard.body.first", Assert.Single((await signals.WaitsAsync(job.Id, default))!).Step);
        bench.Advance(61); await bench.Suspended(flow, signals: signals, job: started.Id); await Save();
        Assert.Equal("guard.catch.second", Assert.Single((await signals.WaitsAsync(job.Id, default))!).Step);
        Assert.Equal(FlowSignalResult.Closed, await signals.SendAsync(job.Id, "first", "{}", "ops", default));
        Assert.Equal(FlowSignalResult.Accepted, await signals.SendAsync(job.Id, "second", "{}", "ops", default));
        await bench.Run(flow, signals: signals, job: started.Id);
    }

    [Fact] public async Task A_wait_that_continued_after_its_time_limit_refuses_a_late_signal()
    {
        const string flow = """{"actions":[{"name":"ok","type":"wait","signal":"approve","timeoutSeconds":60,"onTimeout":"continue"},{"name":"pause","type":"delay","seconds":600}]}""";
        var (bench, signals, started) = await StartApproval(flow); var job = (await ClaimFlow(DateTime.UtcNow.AddSeconds(1)))!;
        await bench.Suspended(flow, signals: signals, job: started.Id); bench.Advance(61); await bench.Suspended(flow, signals: signals, job: started.Id);
        foreach (var (key, value) in bench.Saved) await store.SaveCheckpointAsync(job, key, value, default);
        Assert.Equal(FlowSignalResult.Closed, await signals.SendAsync(job.Id, "approve", "{}", "ops", default));
    }

    [Fact] public async Task A_failed_run_still_accepts_the_signal_so_that_a_retry_can_finish()
    {
        const string flow = """{"actions":[{"name":"guard","type":"scope","actions":[{"name":"ok","type":"wait","signal":"approve","timeoutSeconds":60}],"finally":[{"name":"f","type":"compose","value":1}]}]}""";
        var (bench, signals, started) = await StartApproval(flow); var job = (await ClaimFlow(DateTime.UtcNow.AddSeconds(1)))!;
        await bench.Suspended(flow, signals: signals, job: started.Id); bench.Advance(61);
        Assert.Equal("flow_wait_timeout", await bench.Fails(flow, signals: signals, job: started.Id));
        foreach (var (key, value) in bench.Saved) await store.SaveCheckpointAsync(job, key, value, default);
        Assert.Equal(FlowSignalResult.Accepted, await signals.SendAsync(job.Id, "approve", "{}", "ops", default));
        await bench.Run(flow, signals: signals, job: started.Id);
    }

    [Fact] public async Task Concurrent_signals_of_one_name_have_one_winner()
    {
        var (_, signals, job) = await StartApproval();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => signals.SendAsync(job.Id, "approve", "{}", "u" + n, default)));
        Assert.Equal(1, results.Count(x => x == FlowSignalResult.Accepted)); Assert.Equal(5, results.Count(x => x == FlowSignalResult.Duplicate));
    }

    private const string ParentFlow = """{"actions":[{"name":"kid","type":"flow","flow":"child","version":1,"input":{"n":"{{input.n}}"}}],"output":"{{actions.kid.output}}"}""";

    [Fact] public async Task Child_flow_runs_once_wakes_its_parent_and_returns_its_output()
    {
        await AddFlow("child", OneStep); await AddFlow("parent", ParentFlow); var launcher = Launcher(); var bench = new FlowBench();
        var jobs = new JobStore(factory, participants: [new FlowChildParticipant()]);
        var parent = (await launcher.EnqueueAsync("parent", 1, null, null, null, 3, default)).Job!; var at = DateTime.UtcNow.AddSeconds(2); at = new(at.Ticks / 10 * 10, DateTimeKind.Utc);
        var running = (await jobs.ClaimAsync("w", at, TimeSpan.FromSeconds(30), default))!; Assert.Equal(parent.Id, running.Id);
        Assert.Equal(bench.Now.AddMinutes(5), await bench.Suspended(ParentFlow, """{"n":7}""", launcher: launcher, job: parent.Id));
        bench.Saved.Clear(); await bench.Suspended(ParentFlow, """{"n":7}""", launcher: launcher, job: parent.Id); // Crash before the checkpoint: same child.
        Assert.True(await jobs.SuspendAsync(running, at, at.AddMinutes(5), "kid", default));
        var child = (await jobs.ClaimAsync("w", at, TimeSpan.FromSeconds(30), default))!;
        Assert.Contains("\"input\":{\"n\":7}", child.Payload); Assert.Contains(parent.Id.ToString(), child.Payload); Assert.Null(await jobs.ClaimAsync("w", at, TimeSpan.FromSeconds(30), default));
        Assert.True(await jobs.SuspendAsync(child, at, at, "x", default)); Assert.Equal(at.AddMinutes(5), (await ReadJob(parent.Id)).AvailableUtc); // Not finished: no wake.
        child = (await jobs.ClaimAsync("w", at, TimeSpan.FromSeconds(30), default))!;
        Assert.True(await jobs.CompleteAsync(child, at, null, default, """{"status":"Succeeded","output":42}""")); Assert.Equal(at, (await ReadJob(parent.Id)).AvailableUtc);
        Assert.Equal(42, (await bench.Run(ParentFlow, launcher: launcher, job: parent.Id))["output"]!.GetValue<int>());
    }

    [Fact] public async Task Child_failure_fails_the_step_and_depth_is_limited()
    {
        await AddFlow("child", OneStep); var launcher = Launcher(); var bench = new FlowBench();
        await bench.Suspended(ParentFlow, launcher: launcher);
        await using (var db = factory.CreateDbContext()) await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, JobState.DeadLetter));
        Assert.Equal("flow_child_failed", await bench.Fails(ParentFlow, launcher: launcher));
        Assert.Equal("flow_child_depth", await new FlowBench().Fails(ParentFlow, launcher: launcher, depth: 5));
        Assert.Equal("flow_child_rejected", await new FlowBench().Fails(ParentFlow.Replace("\"version\":1", "\"version\":9", StringComparison.Ordinal), launcher: launcher));
    }

    [Fact] public async Task Flows_upgrade_12_is_repeatable_and_preserves_flows()
    {
        await AddFlow("keep", OneStep); await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"FlowSignals\""); await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal("keep", (await db.Set<FlowRecord>().SingleAsync()).Name);
        var job = await Add(); db.Add(new FlowSignal { JobId = job.Id, Name = "go" }); await db.SaveChangesAsync();
        db.Add(new FlowSignal { JobId = job.Id, Name = "go" }); await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
        db.Add(new FlowSignal { JobId = job.Id, Name = "GO" }); await db.SaveChangesAsync(); // Names are case-sensitive on every provider.
        await db.Jobs.ExecuteDeleteAsync(); Assert.Equal(0, await db.Set<FlowSignal>().CountAsync()); // Retention removes signals with their job.
    }

    [Fact] public async Task Suspended_flow_stages_queue_sends_once()
    {
        await CreateQueue("orders");
        const string flow = """{"actions":[{"name":"s","type":"dbqueue","operation":"send","queue":"orders","body":"x"},{"name":"d","type":"delay","seconds":60}],"output":"{{actions.s.messageId}}"}""";
        await Add(); var (runner, host, jobs) = QueueFlowHarness(); var job = (await Claim())!; string? result = null;
        var e = await Assert.ThrowsAsync<JobSuspendedException>(() => runner.RunAsync(FlowParser.Parse(flow), null, JobContexts.Create(job, jobs, host, _ => { }), default));
        Assert.True(await jobs.SuspendAsync(job, now, now, e.Step, default)); Assert.Empty(await Messages("orders"));
        await using (var db = factory.CreateDbContext()) await db.Checkpoints.Where(x => x.Key == "d").ExecuteUpdateAsync(s => s.SetProperty(x => x.ValueJson, """{"resumeAt":"2020-01-01T00:00:00Z"}"""));
        job = (await Claim())!; result = (await runner.RunAsync(FlowParser.Parse(flow), null, JobContexts.Create(job, jobs, host, _ => { }), default))["output"]!.GetValue<string>();
        Assert.True(await jobs.CompleteAsync(job, now, null, default)); Assert.Equal(result, Assert.Single(await Messages("orders")).MessageId);
    }
}
