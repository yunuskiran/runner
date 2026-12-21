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
    private readonly FakeMail mail = new();

    public FlowDurableTests() => clock = start;

    private FlowRunner Runner()
    {
        var options = Options.Create(new FlowOptions
        {
            Http = { ["shop"] = new HttpConnection { BaseUrl = "https://shop.example.com/api/" } },
            Smtp = { ["smtp"] = new SmtpConnection { Host = "smtp.example.com", From = "runner@example.com" } }
        });
        return new FlowRunner(new FlowConnectors(api, options, mail), new DatabaseCommands(Options.Create(new OperationOptions()))) { Clock = () => clock };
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
}
