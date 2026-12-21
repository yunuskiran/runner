using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

/// <summary>Durable flow steps: suspend points record a checkpoint, suspend the job and resume by replay.</summary>
public sealed class FlowDurableTests
{
    private readonly DateTime start = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private DateTime clock;
    private readonly Dictionary<string, string> saved = [];
    private readonly FakeApi api = new();
    private readonly FlakyApi flaky = new();
    private readonly List<TimeSpan> slept = [];
    private bool useFlaky;
    private readonly FakeMail mail = new();

    public FlowDurableTests() => clock = start;

    private FlowRunner Runner()
    {
        var options = Options.Create(new FlowOptions
        {
            Http = { ["shop"] = new HttpConnection { BaseUrl = "https://shop.example.com/api/" } },
            Smtp = { ["smtp"] = new SmtpConnection { Host = "smtp.example.com", From = "runner@example.com" } }
        });
        return new FlowRunner(new FlowConnectors(useFlaky ? flaky : api, options, mail), new DatabaseCommands(Options.Create(new OperationOptions())))
            { Clock = () => clock, Sleep = (span, _) => { lock (slept) slept.Add(span); return Task.CompletedTask; } };
    }

    private JobContext Context() => new(Guid.NewGuid(), "{}", 1)
    {
        LoadCheckpointsAsync = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(saved)),
        SaveCheckpointAsync = (key, value, _) => { lock (saved) saved.TryAdd(key, value); return Task.CompletedTask; }
    };

    private Task<JsonObject> Run(string json, JsonNode? input = null) => Runner().RunAsync(FlowParser.Parse(json), input, Context(), default);

    private const string DelayFlow = """
        {"actions":[
          {"name":"list","type":"http","connection":"shop","path":"/orders"},
          {"name":"pause","type":"delay","seconds":60},
          {"name":"after","type":"compose","value":"{{actions.list.body.items}}"}
        ]}
        """;

    [Fact] public async Task Delay_suspends_then_completes_on_resume()
    {
        var suspended = await Assert.ThrowsAsync<JobSuspendedException>(() => Run(DelayFlow));
        Assert.Equal((start.AddSeconds(60), "pause"), (suspended.ResumeAtUtc, suspended.Step));
        Assert.Equal(start.AddSeconds(60), DateTime.Parse(JsonNode.Parse(saved["pause"])!["resumeAt"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.AdjustToUniversal));
        Assert.Equal(1, api.Calls);
        clock = start.AddSeconds(61);
        var result = await Run(DelayFlow);
        Assert.Equal("Succeeded", result["status"]!.GetValue<string>());
        Assert.Equal(1, api.Calls); // the http step replays from its checkpoint
    }

    [Fact] public async Task Delay_woken_early_suspends_again()
    {
        await Assert.ThrowsAsync<JobSuspendedException>(() => Run(DelayFlow));
        clock = start.AddSeconds(10);
        Assert.Equal(start.AddSeconds(60), (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(DelayFlow))).ResumeAtUtc);
    }

    [Fact] public async Task Delay_until_expression()
    {
        const string flow = """{"actions":[{"name":"wait","type":"delay","until":"{{input.at}}"}]}""";
        var at = JsonNode.Parse($$"""{"at":"{{start.AddHours(2):O}}"}""");
        Assert.Equal(start.AddHours(2), (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow, at))).ResumeAtUtc);
        saved.Clear();
        Assert.Equal("Succeeded", (await Run(flow, JsonNode.Parse($$"""{"at":"{{start.AddHours(-1):O}}"}""")))["status"]!.GetValue<string>());
        saved.Clear();
        Assert.Equal("flow_delay_invalid_time", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(flow, JsonNode.Parse("""{"at":"soon"}""")))).Code);
        Assert.Equal("flow_delay_too_long", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(flow, JsonNode.Parse($$"""{"at":"{{start.AddDays(32):O}}"}""")))).Code);
    }

    [Fact] public async Task Delay_inside_foreach_suspends_after_every_item_ran_until_the_earliest()
    {
        const string flow = """
            {"actions":[{"name":"each","type":"foreach","items":"{{input.waits}}","concurrency":2,"actions":[
              {"name":"pause","type":"delay","seconds":"{{item}}"},
              {"name":"detail","type":"http","connection":"shop","path":"/orders/1"}]}]}
            """;
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse(flow)); // seconds must be a literal number
        const string literal = """
            {"actions":[{"name":"each","type":"foreach","items":"{{input.ids}}","concurrency":2,"actions":[
              {"name":"detail","type":"http","connection":"shop","path":"/orders/{{item}}"},
              {"name":"pause","type":"delay","seconds":30}]}]}
            """;
        var suspended = await Assert.ThrowsAsync<JobSuspendedException>(() => Run(literal, JsonNode.Parse("""{"ids":[1,2,3]}""")));
        Assert.Equal(start.AddSeconds(30), suspended.ResumeAtUtc);
        Assert.Equal(3, api.Calls); // every item ran up to its delay
        clock = start.AddSeconds(31);
        await Run(literal, JsonNode.Parse("""{"ids":[1,2,3]}"""));
        Assert.Equal(3, api.Calls);
    }

    [Fact] public void Delay_validation()
    {
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"d","type":"delay","seconds":0}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"d","type":"delay","seconds":2678401}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"d","type":"delay"}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"d","type":"delay","seconds":5,"until":"{{input.at}}"}]}"""));
        Assert.Contains("Suspend points need checkpoints",
            Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"checkpoints":false,"actions":[{"name":"d","type":"delay","seconds":5}]}""")).Message);
        Assert.Contains("receive",
            Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""
                {"actions":[{"name":"r","type":"dbqueue","operation":"receive","queue":"orders"},{"name":"d","type":"delay","seconds":5}]}
                """)).Message);
        Assert.Single(FlowParser.Parse("""{"actions":[{"name":"d","type":"delay","seconds":2678400}]}""").Actions);
    }

    private static string RetryFlow(string retry) => $$"""{"actions":[{"name":"get","type":"http","connection":"shop","path":"/orders","retry":{{retry}}}]}""";

    [Fact] public async Task Retry_short_backoff_retries_in_process()
    {
        useFlaky = true; flaky.FailFirst = 2;
        var result = await Run(RetryFlow("""{"count":3,"interval":1}"""));
        Assert.Equal("Succeeded", result["status"]!.GetValue<string>());
        Assert.Equal(3, flaky.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)], slept);
    }

    [Fact] public async Task Retry_long_backoff_suspends()
    {
        useFlaky = true; flaky.FailFirst = 1;
        var suspended = await Assert.ThrowsAsync<JobSuspendedException>(() => Run(RetryFlow("""{"count":3,"interval":120}""")));
        Assert.Equal((start.AddSeconds(120), "get"), (suspended.ResumeAtUtc, suspended.Step));
        Assert.Equal(1, JsonNode.Parse(saved["get#retry1"])!["count"]!.GetValue<int>());
        clock = start.AddSeconds(60);
        Assert.Equal(start.AddSeconds(120), (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(RetryFlow("""{"count":3,"interval":120}""")))).ResumeAtUtc);
        Assert.Equal(1, flaky.Calls); // an early wake does not retry
        clock = start.AddSeconds(121);
        Assert.Equal("Succeeded", (await Run(RetryFlow("""{"count":3,"interval":120}""")))["status"]!.GetValue<string>());
        Assert.Equal(2, flaky.Calls);
    }

    [Fact] public async Task Retry_mixing_short_and_long_backoffs_ends_after_count()
    {
        useFlaky = true; flaky.FailFirst = 1000;
        var flow = RetryFlow("""{"count":4,"interval":10,"type":"exponential"}"""); // 10 s and 20 s in process, 40 s and 80 s suspend
        for (var turn = 0; turn < 2; turn++)
            clock = (await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow))).ResumeAtUtc.AddSeconds(1);
        Assert.Equal("http_status_500", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(flow))).Code);
        Assert.Equal(5, flaky.Calls); // the first call and four retries
    }

    [Fact] public async Task Foreach_one_at_a_time_waits_between_items()
    {
        const string flow = """
            {"actions":[{"name":"each","type":"foreach","items":"{{input.ids}}","actions":[
              {"name":"detail","type":"http","connection":"shop","path":"/orders/{{item}}"},
              {"name":"pause","type":"delay","seconds":30}]}]}
            """;
        for (var item = 1; item <= 3; item++)
        {
            var suspended = await Assert.ThrowsAsync<JobSuspendedException>(() => Run(flow, JsonNode.Parse("""{"ids":[1,2,3]}""")));
            Assert.Equal((item, clock.AddSeconds(30)), (api.Calls, suspended.ResumeAtUtc));
            clock = suspended.ResumeAtUtc;
        }
        Assert.Equal("Succeeded", (await Run(flow, JsonNode.Parse("""{"ids":[1,2,3]}""")))["status"]!.GetValue<string>());
        Assert.Equal(3, api.Calls);
    }

    [Fact] public async Task Retry_exhausted_fails_with_original_code()
    {
        useFlaky = true; flaky.FailFirst = 100;
        Assert.Equal("http_status_500", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(RetryFlow("""{"count":2,"interval":5}""")))).Code);
        Assert.Equal(3, flaky.Calls);
    }

    [Fact] public async Task Retry_exponential_caps_at_maxInterval()
    {
        useFlaky = true; flaky.FailFirst = 100;
        await Assert.ThrowsAsync<JobExecutionException>(() => Run(RetryFlow("""{"count":4,"interval":4,"type":"exponential","maxInterval":10}""")));
        Assert.Equal(4, slept.Count);
        Assert.InRange(slept[0].TotalSeconds, 3.6, 4.4);
        Assert.InRange(slept[1].TotalSeconds, 7.2, 8.8);
        Assert.InRange(slept[2].TotalSeconds, 9, 11);
        Assert.InRange(slept[3].TotalSeconds, 9, 11);
    }

    [Fact] public void Retry_validation()
    {
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse(RetryFlow("""{"count":0,"interval":5}""")));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse(RetryFlow("""{"count":11,"interval":5}""")));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse(RetryFlow("""{"count":2,"interval":5,"type":"linear"}""")));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"c","type":"compose","value":1,"retry":{"count":2,"interval":5}}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"checkpoints":false,"actions":[{"name":"get","type":"http","connection":"shop","path":"/x","retry":{"count":2,"interval":60}}]}"""));
        Assert.Single(FlowParser.Parse("""{"checkpoints":false,"actions":[{"name":"get","type":"http","connection":"shop","path":"/x","retry":{"count":2,"interval":30}}]}""").Actions);
    }
}

internal sealed class FlakyApi : HttpMessageHandler, IHttpClientFactory
{
    public int Calls, FailFirst;
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(Interlocked.Increment(ref Calls) <= FailFirst ? new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") });
}
