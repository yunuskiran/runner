using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

/// <summary>scope (try/catch/finally), switch, parallel, variables and waits as a flow author sees them.</summary>
public sealed class FlowControlTests
{
    private readonly DateTime start = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private DateTime clock;
    private readonly Dictionary<string, string> saved = [];
    private readonly FakeApi api = new();
    private readonly FakeMail mail = new();
    /// <summary>DbQueue sends of one turn; the host publishes only those of the turn that completes the job.</summary>
    private readonly List<string> staged = [];
    private bool failSend;

    public FlowControlTests() => clock = start;

    private sealed class Time(FlowControlTests test) : TimeProvider { public override DateTimeOffset GetUtcNow() => new(test.clock); }
    private FlowRunner Runner() => new(new FlowConnectors(api, TestCatalog.Of(new FlowOptions
    {
        Http = { ["shop"] = new HttpConnection { BaseUrl = "https://shop.example.com/api/" } },
        Smtp = { ["smtp"] = new SmtpConnection { Host = "smtp.example.com", From = "runner@example.com" } }
    }), mail), new DatabaseCommands(Options.Create(new OperationOptions())), clock: new ClusterClock(null!, new Time(this)));

    private JobContext Context() => new(Guid.NewGuid(), "{}", 1)
    {
        LoadCheckpointsAsync = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(saved)),
        SaveCheckpointAsync = (key, value, _) => { lock (saved) saved.TryAdd(key, value); return Task.CompletedTask; },
        InvokeHostAsync = (operation, request, _) =>
        {
            if (failSend) throw new RunnerOperationException("dbqueue_down");
            lock (staged) staged.Add(JsonNode.Parse(request)!["body"]!.GetValue<string>());
            return Task.FromResult("{}");
        }
    };

    private Task<JsonObject> Run(string json, JsonNode? input = null, CancellationToken ct = default) =>
        Runner().RunAsync(FlowParser.Parse(json), input, Context(), ct);

    private static string Mail(string name, string subject) =>
        $$"""{"name":"{{name}}","type":"mail","connection":"smtp","to":["ops@example.com"],"subject":"{{subject}}","body":"x"}""";

    [Fact] public async Task Scope_catch_sees_error_and_finally_always_runs()
    {
        var flow = $$$"""
            {"actions":[
              {"name":"guard","type":"scope",
               "actions":[{"name":"get","type":"http","connection":"shop","path":"/nothing"}],
               "catch":[{{{Mail("alert", "failed {{error.code}} at {{error.action}}")}}}],
               "finally":[{{{Mail("cleanup", "cleanup")}}}]},
              {"name":"after","type":"compose","value":"{{actions.guard.status}}"}
            ]}
            """;
        await Run(flow);
        Assert.Equal(["failed http_status_404 at get", "cleanup"], mail.Sent.Select(x => x.Subject));
        mail.Sent.Clear(); saved.Clear(); // a new job
        await Run(flow.Replace("/nothing", "/orders"));
        Assert.Equal(["cleanup"], mail.Sent.Select(x => x.Subject));
    }

    [Fact] public async Task Scope_fail_in_catch_rethrows_after_finally()
    {
        var flow = $$"""
            {"actions":[{"name":"guard","type":"scope",
              "actions":[{"name":"boom","type":"fail","code":"first"}],
              "catch":[{"name":"again","type":"fail","code":"second"}],
              "finally":[{{Mail("cleanup", "cleanup")}}]}]}
            """;
        Assert.Equal("flow_fail_second", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(flow))).Code);
        Assert.Single(mail.Sent);
        saved.Clear(); // a new job
        var only = """{"actions":[{"name":"guard","type":"scope","actions":[{"name":"boom","type":"fail","code":"first"}],"finally":[{"name":"f","type":"compose","value":1}]}]}""";
        Assert.Equal("flow_fail_first", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(only))).Code);
    }

    [Fact] public async Task Scope_does_not_catch_cancellation()
    {
        using var cancel = new CancellationTokenSource();
        api.OnCall = () => { cancel.Cancel(); return Task.CompletedTask; };
        var flow = $$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"get","type":"http","connection":"shop","path":"/orders"}],
              "catch":[{{Mail("alert", "caught")}}],"finally":[{{Mail("cleanup", "cleanup")}}]}]}
            """;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(flow, null, cancel.Token));
        Assert.Empty(mail.Sent);
    }

    [Fact] public async Task Scope_does_not_catch_suspend()
    {
        var flow = $$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"pause","type":"delay","seconds":60}],
              "catch":[{{Mail("alert", "caught")}}],"finally":[{{Mail("cleanup", "cleanup")}}]}]}
            """;
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow));
        Assert.Empty(mail.Sent);
        clock = start.AddSeconds(61);
        await Run(flow);
        Assert.Equal(["cleanup"], mail.Sent.Select(x => x.Subject));
    }

    [Fact] public async Task Scope_catch_replays_deterministically_after_a_suspend()
    {
        // The try failed once; after the catch suspends, the replay goes straight to catch even if try would now succeed.
        var flow = $$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"get","type":"http","connection":"shop","path":"/nothing"}],
              "catch":[{"name":"pause","type":"delay","seconds":60},{{Mail("alert", "caught {{error.code}}")}}]}]}
            """;
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow));
        clock = start.AddSeconds(61);
        await Run(flow.Replace("/nothing", "/orders"));
        Assert.Equal(["caught http_status_404"], mail.Sent.Select(x => x.Subject));
        Assert.Equal(1, api.Calls);
    }

    [Fact] public async Task Switch_runs_matching_case_or_default()
    {
        const string flow = """
            {"actions":[{"name":"route","type":"switch","on":"{{input.kind}}",
              "cases":[{"value":"a","actions":[{"name":"isA","type":"compose","value":"A"}]},
                       {"value":7,"actions":[{"name":"isSeven","type":"compose","value":"7"}]}],
              "default":[{"name":"other","type":"compose","value":"?"}]},
              {"name":"result","type":"compose","value":"{{actions.route.default}}"}]}
            """;
        foreach (var (input, expected) in new[] { ("\"a\"", "0"), ("7", "1"), ("\"7\"", "1"), ("\"z\"", "default") })
        {
            var scope = await Runner().RunAsync(FlowParser.Parse(flow), JsonNode.Parse($$"""{"kind":{{input}}}"""), new JobContext(Guid.NewGuid(), "{}", 1), default);
            Assert.Equal("Succeeded", scope["status"]!.GetValue<string>());
        }
        var mailFlow = $$$"""
            {"actions":[{"name":"route","type":"switch","on":"{{input.kind}}",
              "cases":[{"value":"a","actions":[{{{Mail("ma", "A")}}}]},{"value":7,"actions":[{{{Mail("m7", "7")}}}]}],
              "default":[{{{Mail("md", "default")}}}]}]}
            """;
        foreach (var input in new[] { "\"a\"", "7", "\"z\"" })
            await Runner().RunAsync(FlowParser.Parse(mailFlow), JsonNode.Parse($$"""{"kind":{{input}}}"""), new JobContext(Guid.NewGuid(), "{}", 1), default);
        Assert.Equal(["A", "7", "default"], mail.Sent.Select(x => x.Subject));
    }

    [Fact] public void Switch_validation()
    {
        var cases = string.Join(",", Enumerable.Range(0, 21).Select(i => $$"""{"value":{{i}},"actions":[{"name":"c{{i}}","type":"compose","value":1}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse($$$"""{"actions":[{"name":"s","type":"switch","on":"{{input.x}}","cases":[{{{cases}}}]}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"s","type":"switch","cases":[{"value":1,"actions":[{"name":"c","type":"compose","value":1}]}]}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"s","type":"switch","on":"{{input.x}}","cases":[]}]}"""));
    }

    [Fact] public async Task Parallel_runs_branches_concurrently()
    {
        // Each branch's first call waits until the other branch has called too: sequential execution would deadlock.
        var arrived = 0; var both = new TaskCompletionSource();
        api.OnCall = async () => { if (Interlocked.Increment(ref arrived) == 2) both.SetResult(); await both.Task.WaitAsync(TimeSpan.FromSeconds(5)); };
        const string flow = """
            {"actions":[{"name":"fan","type":"parallel","branches":[
              {"name":"left","actions":[{"name":"l","type":"http","connection":"shop","path":"/orders/1"}]},
              {"name":"right","actions":[{"name":"r","type":"http","connection":"shop","path":"/orders/2"}]}]},
              {"name":"sum","type":"compose","value":"{{actions.l.body.total}}-{{actions.r.body.total}}"}]}
            """;
        Assert.Equal("Succeeded", (await Run(flow))["status"]!.GetValue<string>());
        Assert.Contains("fan.b0.l", saved.Keys); Assert.Contains("fan.b1.r", saved.Keys);
    }

    [Fact] public async Task Parallel_suspends_until_earliest_branch()
    {
        const string flow = """
            {"actions":[{"name":"fan","type":"parallel","branches":[
              {"name":"slow","actions":[{"name":"d60","type":"delay","seconds":60}]},
              {"name":"fast","actions":[{"name":"d30","type":"delay","seconds":30}]}]}]}
            """;
        Assert.Equal(start.AddSeconds(30), (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow))).ResumeAtUtc);
        clock = start.AddSeconds(31);
        Assert.Equal(start.AddSeconds(60), (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow))).ResumeAtUtc);
        clock = start.AddSeconds(61);
        Assert.Equal("Succeeded", (await Run(flow))["status"]!.GetValue<string>());
    }

    [Fact] public async Task Parallel_failure_wins_over_suspend()
    {
        const string flow = """
            {"actions":[{"name":"fan","type":"parallel","branches":[
              {"name":"wait","actions":[{"name":"d","type":"delay","seconds":60}]},
              {"name":"bad","actions":[{"name":"x","type":"fail","code":"broken"}]}]}]}
            """;
        Assert.Equal("flow_fail_broken", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(flow))).Code);
    }

    [Fact] public void Parallel_validation()
    {
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"p","type":"parallel","branches":[{"name":"a","actions":[{"name":"x","type":"compose","value":1}]}]}]}"""));
        var many = string.Join(",", Enumerable.Range(0, 11).Select(i => $$"""{"name":"b{{i}}","actions":[{"name":"x{{i}}","type":"compose","value":1}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse($$"""{"actions":[{"name":"p","type":"parallel","branches":[{{many}}]}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"s","type":"scope","actions":[]}]}"""));
    }

    [Fact] public async Task Variables_init_set_increment_append()
    {
        var flow = $$$"""
            {"actions":[
              {"name":"total","type":"variable","op":"init","variable":"total","value":0},
              {"name":"names","type":"variable","op":"init","variable":"names","value":[]},
              {"name":"label","type":"variable","op":"init","variable":"label","value":"n"},
              {"name":"each","type":"foreach","items":"{{input.items}}","actions":[
                {"name":"add","type":"variable","op":"increment","variable":"total","value":"{{item.n}}"},
                {"name":"keep","type":"variable","op":"append","variable":"names","value":"{{item.name}}"},
                {"name":"tag","type":"variable","op":"append","variable":"label","value":"{{item.n}}"}]},
              {"name":"rename","type":"variable","op":"set","variable":"label","value":"{{variables.label}}!"},
              {{{Mail("report", "{{variables.total}} {{variables.names}} {{variables.label}}")}}}
            ]}
            """;
        await Run(flow, JsonNode.Parse("""{"items":[{"n":2,"name":"a"},{"n":3.5,"name":"b"}]}"""));
        Assert.Equal("5.5 [\"a\",\"b\"] n23.5!", Assert.Single(mail.Sent).Subject);
    }

    [Fact] public async Task Variables_replay_after_suspend()
    {
        var flow = $$$"""
            {"actions":[
              {"name":"count","type":"variable","op":"init","variable":"count","value":0},
              {"name":"one","type":"variable","op":"increment","variable":"count"},
              {"name":"pause","type":"delay","seconds":60},
              {"name":"two","type":"variable","op":"increment","variable":"count"},
              {{{Mail("report", "count {{variables.count}}")}}}
            ]}
            """;
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow));
        clock = start.AddSeconds(61);
        await Run(flow);
        Assert.Equal("count 2", Assert.Single(mail.Sent).Subject);
    }

    [Fact] public void Variables_write_in_parallel_is_rejected()
    {
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""
            {"actions":[{"name":"v","type":"variable","op":"init","variable":"v","value":0},
              {"name":"p","type":"parallel","branches":[{"name":"a","actions":[{"name":"x","type":"variable","op":"increment","variable":"v"}]},
                {"name":"b","actions":[{"name":"y","type":"compose","value":1}]}]}]}
            """));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""
            {"actions":[{"name":"v","type":"variable","op":"init","variable":"v","value":0},
              {"name":"e","type":"foreach","items":"{{input.x}}","concurrency":2,"actions":[{"name":"x","type":"variable","op":"set","variable":"v","value":1}]}]}
            """));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"v","type":"variable","op":"reset","variable":"v"}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"v","type":"variable","op":"init","variable":"9bad","value":0}]}"""));
    }

    [Fact] public async Task Variables_limits()
    {
        var many = string.Join(",", Enumerable.Range(0, 51).Select(i => $$"""{"name":"v{{i}}","type":"variable","op":"init","variable":"v{{i}}","value":0}"""));
        Assert.Equal("flow_variables_too_large", (await Assert.ThrowsAsync<JobExecutionException>(() => Run($$"""{"actions":[{{many}}]}"""))).Code);
        var big = $$$"""
            {"actions":[{"name":"s","type":"variable","op":"init","variable":"s","value":""},
              {"name":"e","type":"foreach","items":"{{input.items}}","actions":[{"name":"a","type":"variable","op":"append","variable":"s","value":"{{input.chunk}}"}]}]}
            """;
        var input = new JsonObject { ["items"] = new JsonArray(Enumerable.Range(0, 70).Select(_ => (JsonNode?)JsonValue.Create(1)).ToArray()), ["chunk"] = new string('x', 1024) };
        Assert.Equal("flow_variables_too_large", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(big, input))).Code);
    }

    [Fact] public async Task Variables_unknown_name_fails()
    {
        Assert.Equal("flow_expression_invalid", (await Assert.ThrowsAsync<JobExecutionException>(() =>
            Run("""{"actions":[{"name":"x","type":"variable","op":"set","variable":"nope","value":1}]}"""))).Code);
        Assert.Equal("flow_expression_invalid", (await Assert.ThrowsAsync<JobExecutionException>(() =>
            Run("""{"actions":[{"name":"v","type":"variable","op":"init","variable":"v","value":"a"},{"name":"x","type":"variable","op":"increment","variable":"v"}]}"""))).Code);
    }

    private const string Pause = """{"name":"pause","type":"delay","seconds":60}""";
    private static string Send(string name, string body) => $$"""{"name":"{{name}}","type":"dbqueue","operation":"send","queue":"q","body":"{{body}}"}""";
    private static string Get(string name, string path) => $$"""{"name":"{{name}}","type":"http","connection":"shop","path":"{{path}}"}""";

    /// <summary>Runs until the first suspend, then again after it; returns the calls the second turn made.</summary>
    private async Task<int> SuspendThenResume(string flow, JsonNode? input = null)
    {
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow, input));
        var calls = api.Calls; staged.Clear(); clock = clock.AddSeconds(61);
        await Run(flow, input);
        return api.Calls - calls;
    }

    [Fact] public async Task Replay_after_a_caught_error_keeps_variables_outputs_and_sends_of_the_try()
    {
        var flow = $$$"""
            {"actions":[
              {"name":"v","type":"variable","op":"init","variable":"v","value":"old"},
              {"name":"guard","type":"scope","actions":[
                 {"name":"set","type":"variable","op":"set","variable":"v","value":"new"},
                 {{{Get("ok", "/orders/1")}}}, {{{Send("early", "early")}}}, {{{Get("bad", "/nothing")}}}, {{{Send("never", "never")}}}],
               "catch":[{{{Pause}}},{{{Mail("alert", "{{variables.v}} {{actions.ok.body.total}} {{error.action}}")}}}]}]}
            """;
        Assert.Equal(0, await SuspendThenResume(flow));
        Assert.Equal("new 10 bad", Assert.Single(mail.Sent).Subject);
        Assert.Equal(["early"], staged);
    }

    [Fact] public async Task Replay_after_a_failed_parallel_try_does_not_run_steps_that_never_finished()
    {
        // "slow" is cancelled by the failure of "bad": its call never finished and must not be made by the replay.
        var flow = $$$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"fan","type":"parallel","branches":[
                 {"name":"bad","actions":[{{{Get("ok", "/orders/1")}}},{{{Send("sent", "sent")}}},{"name":"x","type":"fail","code":"broken"}]},
                 {"name":"late","actions":[{"name":"long","type":"delay","seconds":30},{{{Get("after", "/orders/2")}}},{{{Send("never", "never")}}}]}]}],
               "catch":[{{{Pause}}},{{{Mail("alert", "{{error.code}} {{actions.ok.body.total}}")}}}]}]}
            """;
        Assert.Equal(0, await SuspendThenResume(flow));
        Assert.Equal("flow_fail_broken 10", Assert.Single(mail.Sent).Subject);
        Assert.Equal(["sent"], staged);
    }

    [Fact] public async Task Replay_after_a_failed_foreach_try_sends_only_what_was_sent()
    {
        var flow = $$$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"each","type":"foreach","items":"{{input.ids}}","concurrency":2,"actions":[
                 {{{Send("s", "{{item}}")}}},{{{Get("g", "/{{item}}")}}}]}],
               "catch":[{{{Pause}}}]}]}
            """;
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow, JsonNode.Parse("""{"ids":["a","b","c","d","e","f"]}""")));
        var first = staged.Order().ToArray(); staged.Clear(); clock = clock.AddSeconds(61);
        Assert.True(first.Length < 6);
        await Run(flow, JsonNode.Parse("""{"ids":["a","b","c","d","e","f"]}"""));
        Assert.Equal(first, staged.Order());
    }

    [Fact] public async Task Replay_that_cannot_repeat_a_send_fails_the_attempt()
    {
        var flow = $$$"""{"actions":[{"name":"guard","type":"scope","actions":[{{{Send("s", "x")}}},{{{Get("bad", "/nothing")}}}],"catch":[{{{Pause}}}]}]}""";
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow));
        clock = clock.AddSeconds(61); failSend = true;
        Assert.Equal("dbqueue_down", (await Assert.ThrowsAnyAsync<RunnerOperationException>(() => Run(flow))).Code);
    }

    [Fact] public async Task Finally_that_suspends_does_not_run_the_failed_step_again()
    {
        var flow = $$$"""{"actions":[{"name":"guard","type":"scope","actions":[{{{Get("bad", "/nothing")}}},{{{Mail("later", "later")}}}],"finally":[{{{Pause}}}]}]}""";
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow));
        clock = clock.AddSeconds(61);
        Assert.Equal("http_status_404", (await Assert.ThrowsAnyAsync<RunnerOperationException>(() => Run(flow.Replace("/nothing", "/orders")))).Code);
        Assert.Equal(1, api.Calls); Assert.Empty(mail.Sent);
    }

    [Fact] public async Task Finally_that_suspends_does_not_run_the_failed_catch_step_again()
    {
        var flow = $$$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"boom","type":"fail","code":"first"}],
              "catch":[{{{Get("bad", "/nothing")}}}],"finally":[{{{Pause}}}]}]}
            """;
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow));
        clock = clock.AddSeconds(61);
        Assert.Equal("http_status_404", (await Assert.ThrowsAnyAsync<RunnerOperationException>(() => Run(flow.Replace("/nothing", "/orders")))).Code);
        Assert.Equal(1, api.Calls);
    }

    [Fact] public async Task Error_action_names_the_step_with_the_invalid_expression()
    {
        var flow = $$$"""
            {"actions":[{"name":"guard","type":"scope","actions":[{"name":"c","type":"condition","if":{"left":"x","op":"greaterThan","right":1},"actions":[{"name":"n","type":"compose","value":1}]}],
              "catch":[{{{Mail("alert", "{{error.code}} {{error.action}}")}}}]}]}
            """;
        await Run(flow);
        Assert.Equal("flow_expression_invalid c", Assert.Single(mail.Sent).Subject);
    }

    [Fact] public async Task Parallel_outputs_are_never_lost()
    {
        const int threads = 4, rounds = 5000;
        var threw = 0;
        var scopes = Enumerable.Range(0, rounds).Select(_ => new FlowScope(null, Guid.NewGuid())).ToArray();
        using var together = new Barrier(threads);
        await Task.WhenAll(Enumerable.Range(0, threads).Select(t => Task.Factory.StartNew(() =>
        {
            foreach (var scope in scopes)
            {
                together.SignalAndWait();
                try { for (var i = 0; i < 4; i++) scope.Set($"a{t}_{i}", i); }
                catch (Exception) { Interlocked.Increment(ref threw); } // keep the other threads' barrier moving
            }
        }, TaskCreationOptions.LongRunning)));
        var lost = scopes.Count(s => Enumerable.Range(0, threads * 4).Any(n => !s.TryGetAction($"a{n / 4}_{n % 4}", out _)));
        Assert.Equal((0, 0), (threw, lost));
    }

    [Fact] public async Task Variables_increment_by_a_live_number()
    {
        var flow = $$$"""
            {"actions":[{"name":"n","type":"variable","op":"init","variable":"n","value":1},{{{Get("get", "/orders")}}},
              {"name":"a","type":"variable","op":"increment","variable":"n","value":"{{length(actions.get.body.items)}}"},
              {"name":"b","type":"variable","op":"increment","variable":"n","value":"{{actions.get.status}}"},
              {{{Mail("report", "{{variables.n}}")}}}]}
            """;
        await Run(flow);
        Assert.Equal("204", Assert.Single(mail.Sent).Subject);
        Assert.Equal("flow_expression_invalid", (await Assert.ThrowsAsync<JobExecutionException>(() =>
            Run("""{"actions":[{"name":"v","type":"variable","op":"init","variable":"v","value":1e300},{"name":"x","type":"variable","op":"increment","variable":"v"}]}"""))).Code);
    }

    [Fact] public void Increment_by_text_is_rejected_at_registration()
    {
        static string By(string value) => $$"""{"actions":[{"name":"v","type":"variable","op":"init","variable":"v","value":1},{"name":"x","type":"variable","op":"increment","variable":"v","value":{{value}}}]}""";
        Assert.Contains("increment", Assert.Throws<FlowValidationException>(() => FlowParser.Parse(By("\"\""))).Message);
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse(By("\"abc\"")));
        Assert.NotNull(FlowParser.Parse(By("2"))); Assert.NotNull(FlowParser.Parse(By("\"{{input.n}}\"")));
    }

    [Fact] public async Task Foreach_one_at_a_time_waits_between_items()
    {
        const string flow = """{"actions":[{"name":"each","type":"foreach","items":"{{input.ids}}","actions":[{"name":"detail","type":"http","connection":"shop","path":"/orders/{{item}}"},{"name":"pause","type":"delay","seconds":30}]}]}""";
        var input = JsonNode.Parse("""{"ids":[1,2,3]}""");
        for (var item = 1; item <= 3; item++)
        {
            var suspended = await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow, input));
            Assert.Equal((item, clock.AddSeconds(30)), (api.Calls, suspended.ResumeAtUtc)); clock = suspended.ResumeAtUtc;
        }
        await Run(flow, input); Assert.Equal(3, api.Calls);
    }

    [Theory]
    [InlineData("schedule:x:1", true)] [InlineData("runner-hook:demo:1", true)] [InlineData("dbqueue:a:b", true)] [InlineData("runner-flow:a:b", true)]
    [InlineData("order-7", false)] [InlineData("Schedule", false)] [InlineData(null, false)]
    public void Callers_cannot_use_the_keys_runner_assigns(string? key, bool reserved) => Assert.Equal(reserved, Admission.ReservedKey(key));
}
