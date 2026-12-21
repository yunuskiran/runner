using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

/// <summary>scope (try/catch/finally), switch, parallel and variables.</summary>
public sealed class FlowControlTests
{
    private readonly DateTime start = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private DateTime clock;
    private readonly Dictionary<string, string> saved = [];
    private readonly FakeApi api = new();
    private readonly FakeMail mail = new();

    public FlowControlTests() => clock = start;

    private FlowRunner Runner() => new(new FlowConnectors(api, Options.Create(new FlowOptions
    {
        Http = { ["shop"] = new HttpConnection { BaseUrl = "https://shop.example.com/api/" } },
        Smtp = { ["smtp"] = new SmtpConnection { Host = "smtp.example.com", From = "runner@example.com" } }
    }), mail), new DatabaseCommands(Options.Create(new OperationOptions()))) { Clock = () => clock };

    private JobContext Context() => new(Guid.NewGuid(), "{}", 1)
    {
        LoadCheckpointsAsync = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(saved)),
        SaveCheckpointAsync = (key, value, _) => { lock (saved) saved.TryAdd(key, value); return Task.CompletedTask; }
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
               "catch":[{{{Mail("alert", "failed {{actions.guard.error.code}} at {{actions.guard.error.action}}")}}}],
               "finally":[{{{Mail("cleanup", "cleanup")}}}]},
              {"name":"after","type":"compose","value":"{{actions.guard.status}}"}
            ]}
            """;
        await Run(flow);
        Assert.Equal(["failed http_status_404 at guard.try.get", "cleanup"], mail.Sent.Select(x => x.Subject));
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
              "catch":[{"name":"pause","type":"delay","seconds":60},{{Mail("alert", "caught {{actions.guard.error.code}}")}}]}]}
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
              {"name":"result","type":"compose","value":"{{actions.route.case}}"}]}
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
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"s","type":"switch","on":"{{input.x}}","cases":[{"value":1,"actions":[]}]}]}"""));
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
        Assert.Contains("fan.left.l", saved.Keys); Assert.Contains("fan.right.r", saved.Keys);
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
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""
            {"actions":[{"name":"p","type":"parallel","branches":[{"name":"a","actions":[{"name":"x","type":"compose","value":1}]},{"name":"a","actions":[{"name":"y","type":"compose","value":1}]}]}]}
            """));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"s","type":"scope","actions":[]}]}"""));
    }
}
