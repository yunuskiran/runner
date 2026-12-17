using System.Net;
using System.Net.Mail;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

internal static class TestModules
{
    // Register before any RunnerDb is created so every test database includes module tables.
    [ModuleInitializer] internal static void Register() { foreach (var module in new IRunnerModule[] { new OperationsModule(), new ScriptingModule(), new FlowsModule(), new Runner.Integration.IntegrationModule(), new Runner.DbQueue.DbQueueModule() }) RunnerModules.Register(module); }
}

public sealed class FlowDefinitionTests
{
    [Fact] public void Parser_rejects_templated_sql_duplicate_names_unknown_types_and_absolute_urls()
    {
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"a","type":"database","connection":"db","commandText":"DELETE FROM t WHERE id={{input.id}}"}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"a","type":"compose","value":1},{"name":"a","type":"compose","value":2}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"a","type":"shell","value":1}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"a","type":"http","connection":"c","path":"https://evil.example/x"}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[{"name":"a","type":"compose","value":1,"actions":[{"name":"b","type":"compose","value":1}]}]}"""));
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse("""{"actions":[]}"""));
        var deep = """{"name":"x5","type":"compose","value":1}""";
        for (var i = 4; i >= 1; i--) deep = $$$"""{"name":"x{{{i}}}","type":"foreach","items":"{{input.a}}","actions":[{{{deep}}}]}""";
        Assert.Throws<FlowValidationException>(() => FlowParser.Parse($$"""{"actions":[{{deep}}]}"""));
        var ok = FlowParser.Parse("""{"checkpoints":false,"actions":[{"name":"a","type":"foreach","items":"{{input.list}}","concurrency":4,"actions":[{"name":"b","type":"compose","value":"{{item}}"}]}]}""");
        Assert.False(ok.Checkpoints); Assert.Single(ok.Actions[0].Actions);
    }

    [Fact] public void Templates_keep_types_interpolate_strings_and_resolve_scopes()
    {
        var root = new FlowScope(JsonNode.Parse("""{"list":[{"id":7,"name":"A"}],"n":"5"}"""), Guid.Empty);
        root.Set("get", JsonNode.Parse("""{"body":{"items":[1,2,3]}}"""));
        Assert.Equal(3, FlowTemplate.EvaluateString("{{ length(actions.get.body.items) }}", root)!.GetValue<int>());
        Assert.IsType<JsonArray>(FlowTemplate.EvaluateString("{{actions.get.body.items}}", root));
        var item = root.Child(JsonNode.Parse("""{"id":7}"""), 0);
        item.Set("detail", JsonNode.Parse("""{"total":12.5}"""));
        Assert.Equal("order 7 = 12.5 (#0)", FlowTemplate.Render("order {{item.id}} = {{actions.detail.total}} (#{{index}})", item));
        Assert.Equal("[1,2,3]", FlowTemplate.Render("{{actions.get.body.items}}", item)); // outer actions are visible inside items
        Assert.Equal("a%2Fb", FlowTemplate.Render("{{input.x}}", new FlowScope(JsonNode.Parse("""{"x":"a/b"}"""), Guid.Empty), Uri.EscapeDataString));
        Assert.Null(FlowTemplate.EvaluateString("{{input.missing.deeper}}", root));
        Assert.Throws<FlowValidationException>(() => FlowTemplate.EvaluateString("{{ actions.nope }}", root));
        Assert.Throws<FlowValidationException>(() => FlowTemplate.EvaluateString("{{ System.IO.File.Delete('x') }}", root));
        Assert.True(FlowTemplate.Compare("greaterThan", JsonNode.Parse("\"10\""), JsonValue.Create(9)));
        Assert.True(FlowTemplate.Compare("equals", JsonValue.Create(5), JsonValue.Create(5.0m)));
        Assert.True(FlowTemplate.Compare("contains", JsonNode.Parse("[1,2]"), JsonValue.Create(2)));
        Assert.True(FlowTemplate.Compare("notExists", null, null));
    }

    [Theory]
    [InlineData("orders/7", "https://api.example.com/v1/orders/7")]
    [InlineData("/orders?x=1", "https://api.example.com/v1/orders?x=1&page=2")]
    public void Http_paths_stay_under_the_connection(string path, string expected) =>
        Assert.Equal(expected, FlowConnectors.ResolveUri("https://api.example.com/v1", path, path.Contains('?') ? new Dictionary<string, string> { ["page"] = "2" } : []).AbsoluteUri);

    [Theory]
    [InlineData("../admin")] [InlineData("//evil.example/x")] [InlineData("https://evil.example")] [InlineData("..%2F..%2Fadmin")] [InlineData("a\\..\\..\\b")]
    public void Http_paths_cannot_escape_the_connection(string path)
    {
        var e = Record.Exception(() => FlowConnectors.ResolveUri("https://api.example.com/v1/", path, new Dictionary<string, string>()));
        if (e is null) Assert.StartsWith("https://api.example.com/v1/", FlowConnectors.ResolveUri("https://api.example.com/v1/", path, new Dictionary<string, string>()).AbsoluteUri);
        else Assert.IsType<JobExecutionException>(e);
    }
}

/// <summary>Fake HTTP backend: GET /orders returns ids, GET /orders/{id} returns a detail; every call is counted.</summary>
internal sealed class FakeApi : HttpMessageHandler, IHttpClientFactory
{
    public int Calls;
    public readonly List<string> Paths = [];
    public Func<Task>? OnCall;
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (OnCall is not null) await OnCall();
        Interlocked.Increment(ref Calls);
        lock (Paths) Paths.Add(request.RequestUri!.PathAndQuery);
        var path = request.RequestUri!.AbsolutePath;
        var json = path.EndsWith("/orders", StringComparison.Ordinal) ? """{"items":[{"id":1},{"id":2},{"id":3}]}"""
            : path.Contains("/orders/", StringComparison.Ordinal) ? $$"""{"id":{{path.Split('/')[^1]}},"total":{{int.Parse(path.Split('/')[^1]) * 10}}}"""
            : null;
        return json is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

internal sealed class FakeMail : IFlowMailSender
{
    public readonly List<MailMessage> Sent = [];
    public Task SendAsync(SmtpConnection connection, MailMessage message, CancellationToken ct)
    { lock (Sent) Sent.Add(new MailMessage(message.From!.Address, message.To[0].Address, message.Subject, message.Body)); return Task.CompletedTask; }
}

public sealed partial class StoreTests
{
    private const string OrderFlow = """
        {"actions":[
          {"name":"list","type":"http","connection":"shop","path":"/orders"},
          {"name":"each","type":"foreach","items":"{{actions.list.body.items}}","concurrency":2,"actions":[
            {"name":"detail","type":"http","connection":"shop","path":"/orders/{{item.id}}"},
            {"name":"big","type":"condition","if":{"left":"{{actions.detail.body.total}}","op":"greaterThan","right":15},
             "actions":[{"name":"flag","type":"compose","value":"{{item.id}}"}]}
          ]},
          {"name":"notify","type":"mail","connection":"smtp","to":["ops@example.com"],"subject":"Synced {{actions.each.count}} orders","body":"<b>{{input.who}}</b>","html":true}
        ]}
        """;

    private static (FlowRunner Runner, FakeApi Api, FakeMail Mail) FlowHarness()
    {
        var api = new FakeApi(); var mail = new FakeMail();
        var options = Options.Create(new FlowOptions
        {
            Http = { ["shop"] = new HttpConnection { BaseUrl = "https://shop.example.com/api/" } },
            Smtp = { ["smtp"] = new SmtpConnection { Host = "smtp.example.com", From = "runner@example.com" } }
        });
        return (new FlowRunner(new FlowConnectors(api, options, mail), new DatabaseCommands(Options.Create(new OperationOptions()))), api, mail);
    }

    [Fact] public async Task Flow_lists_iterates_details_branches_and_mails_then_replays_checkpoints_on_retry()
    {
        var (runner, api, mail) = FlowHarness();
        var saved = new Dictionary<string, string>();
        var crashAfter = 3; // Simulate an attempt dying after three checkpoints.
        var job = Guid.NewGuid();
        JobContext Context() => new(job, "{}", 1)
        {
            LoadCheckpointsAsync = _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(saved)),
            SaveCheckpointAsync = (key, value, _) =>
            {
                lock (saved) { if (saved.Count >= crashAfter) throw new OperationCanceledException("lease lost"); saved.TryAdd(key, value); }
                return Task.CompletedTask;
            }
        };
        var flow = FlowParser.Parse(OrderFlow);
        var input = JsonNode.Parse("""{"who":"<ops>"}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(flow, input, Context(), default));
        Assert.Empty(mail.Sent);
        var firstCalls = api.Calls;
        crashAfter = int.MaxValue;
        var result = await runner.RunAsync(flow, input, Context(), default);
        // list + 3 details = 4 calls in total, plus at most one repeated in-flight call from the crashed attempt.
        Assert.InRange(api.Calls, 4, 5);
        Assert.Equal(3, result["replayedActions"]!.GetValue<int>());
        Assert.InRange(firstCalls, 3, 4);
        var sent = Assert.Single(mail.Sent);
        Assert.Equal("Synced 3 orders", sent.Subject);
        Assert.Equal("<b>&lt;ops&gt;</b>", sent.Body); // HTML bodies encode values.
        Assert.Contains("each[2].detail", saved.Keys); Assert.Contains("notify", saved.Keys);
        Assert.DoesNotContain(saved.Keys, k => k.Contains("flag", StringComparison.Ordinal)); // compose is recomputed, not stored.
    }

    [Fact] public async Task Flow_fails_with_safe_codes_for_http_status_and_fail_action()
    {
        var (runner, _, _) = FlowHarness();
        var context = new JobContext(Guid.NewGuid(), "{}", 1);
        var missing = FlowParser.Parse("""{"actions":[{"name":"a","type":"http","connection":"shop","path":"/nothing"}]}""");
        Assert.Equal("http_status_404", (await Assert.ThrowsAsync<JobExecutionException>(() => runner.RunAsync(missing, null, context, default))).Code);
        var tolerant = FlowParser.Parse("""
            {"actions":[{"name":"a","type":"http","connection":"shop","path":"/nothing","failOnStatus":false},
            {"name":"b","type":"condition","if":{"left":"{{actions.a.status}}","op":"equals","right":404},"actions":[{"name":"stop","type":"fail","code":"not_found"}]}]}
            """);
        Assert.Equal("flow_fail_not_found", (await Assert.ThrowsAsync<JobExecutionException>(() => runner.RunAsync(tolerant, null, context, default))).Code);
    }

    [Fact] public async Task Checkpoints_are_lease_fenced_first_write_wins_and_retained_with_the_job()
    {
        await Add();
        var job = (await Claim())!;
        await store.SaveCheckpointAsync(job, "a", """{"v":1}""", default);
        await store.SaveCheckpointAsync(job, "a", """{"v":2}""", default);
        Assert.Equal("""{"v":1}""", (await store.LoadCheckpointsAsync(job.Id, default))["a"]);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCheckpointAsync(job, "", "{}", default));
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveCheckpointAsync(job, "bad", "{not json", default));
        var next = (await Claim(now.AddSeconds(31)))!; // Lease expired: the old attempt is fenced out.
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.SaveCheckpointAsync(job, "late", "1", default));
        await store.SaveCheckpointAsync(next, "b", "2", default);
        Assert.Equal(["a", "b"], (await store.LoadCheckpointsAsync(job.Id, default)).Keys.Order());
        Assert.True(await store.CompleteAsync(next, now.AddSeconds(32), null, default));
        await store.MaintainAsync(now.AddDays(30), 14, default);
        Assert.Empty(await store.LoadCheckpointsAsync(job.Id, default));
    }

    [Fact] public async Task Checkpoint_and_flow_upgrades_preserve_data_and_are_repeatable()
    {
        var original = await Add();
        await using var db = factory.CreateDbContext();
        db.Set<FlowRecord>().Add(new FlowRecord { Name = "keep", Version = 1, DefinitionJson = OrderFlow, DefinitionHash = "h" });
        await db.SaveChangesAsync();
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal(original.Id, (await db.Jobs.SingleAsync()).Id);
        Assert.Equal("keep", (await db.Set<FlowRecord>().SingleAsync()).Name);
        // Drop the module tables, as on a database created before versions 7/8, then upgrade twice.
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer() ? "DROP TABLE [dbo].[Flows]; DROP TABLE [dbo].[Checkpoints]" : "DROP TABLE \"Flows\"; DROP TABLE \"Checkpoints\"");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Empty(await db.Set<FlowRecord>().ToListAsync());
        Assert.Empty(await db.Checkpoints.ToListAsync());
        Assert.Equal(original.Id, (await db.Jobs.SingleAsync()).Id);
        db.Set<FlowRecord>().Add(new FlowRecord { Name = "keep", Version = 1, DefinitionJson = "{}", DefinitionHash = "h" }); await db.SaveChangesAsync();
        db.Set<FlowRecord>().Add(new FlowRecord { Name = "keep", Version = 1, DefinitionJson = "{}", DefinitionHash = "h" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); // Unique (Name, Version) survives the upgrade.
    }
}
