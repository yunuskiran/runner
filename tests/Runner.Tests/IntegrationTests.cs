using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Runner.Integration;
using Xunit;
namespace Runner.Tests;

public sealed class IntegrationDefinitionTests
{
    private const string DbToDb = """
        {"source":{"type":"database","connection":"erp","query":"SELECT id, name, updated_at FROM orders WHERE updated_at > @watermark"},
         "target":{"type":"database","connection":"dw","table":"dbo.Orders","mode":"upsert","keys":["Id"]},
         "mappings":[{"target":"Id","source":"id","type":"Int64"},{"target":"Name","source":"name","transform":"trim"},{"target":"Source","value":"erp"}],
         "watermark":{"column":"updated_at","type":"DateTime","initial":"2020-01-01T00:00:00Z"}}
        """;

    [Fact] public void Parses_a_valid_definition_with_defaults()
    {
        var d = IntegrationParser.Parse(DbToDb);
        Assert.Equal(500, d.BatchSize);
        Assert.Equal(3, d.Mappings.Count);
        Assert.Equal("updated_at", d.Watermark!.Column);
    }

    [Theory]
    [InlineData("\"table\":\"dbo.Orders\"", "\"table\":\"Orders; DROP TABLE x\"")]
    [InlineData("\"table\":\"dbo.Orders\"", "\"table\":\"a.b.c\"")]
    [InlineData("\"keys\":[\"Id\"]", "\"keys\":[\"Missing\"]")]
    [InlineData("\"keys\":[\"Id\"]", "\"keys\":[]")]
    [InlineData("\"target\":\"Name\"", "\"target\":\"Na me\"")]
    [InlineData("\"source\":\"name\",", "\"source\":\"name\",\"value\":1,")]
    [InlineData("\"transform\":\"trim\"", "\"transform\":\"exec\"")]
    [InlineData("\"type\":\"Int64\"", "\"type\":\"Object\"")]
    [InlineData("\"initial\":\"2020-01-01T00:00:00Z\"", "\"initial\":\"yesterday\"")]
    [InlineData("\"type\":\"database\",\"connection\":\"erp\"", "\"type\":\"shell\",\"connection\":\"erp\"")]
    [InlineData("\"mode\":\"upsert\"", "\"mode\":\"truncate\"")]
    [InlineData("\"mappings\"", "\"unknown\":1,\"mappings\"")]
    public void Rejects_unsafe_or_inconsistent_definitions(string find, string replace)
    {
        Assert.Contains(find, DbToDb);
        Assert.Throws<IntegrationValidationException>(() => IntegrationParser.Parse(DbToDb.Replace(find, replace, StringComparison.Ordinal)));
    }

    [Fact] public void Http_paths_must_be_relative()
    {
        var json = """{"source":{"type":"http","connection":"api","path":"https://evil.example/x"},"target":{"type":"http","connection":"api","path":"/sink"},"mappings":[{"target":"a","source":"a"}]}""";
        Assert.Throws<IntegrationValidationException>(() => IntegrationParser.Parse(json));
        Assert.Throws<IntegrationValidationException>(() => IntegrationParser.Parse(json.Replace("https://evil.example/x", "/ok").Replace("\"/sink\"", "\"//evil.example/sink\"")));
    }

    [Fact] public void Builds_quoted_parameterized_statements_per_provider()
    {
        var d = IntegrationParser.Parse(DbToDb);
        Assert.Equal("""INSERT INTO "dbo"."Orders" ("Id","Name","Source") VALUES (@p0_0,@p0_1,@p0_2),(@p1_0,@p1_1,@p1_2) ON CONFLICT ("Id") DO UPDATE SET "Name"=EXCLUDED."Name","Source"=EXCLUDED."Source" """.TrimEnd(),
            IntegrationSql.Build(d, mssql: false, rows: 2));
        Assert.Equal("MERGE INTO [dbo].[Orders] WITH (HOLDLOCK) AS t USING (VALUES (@p0_0,@p0_1,@p0_2)) AS s ([Id],[Name],[Source]) ON t.[Id]=s.[Id] " +
            "WHEN MATCHED THEN UPDATE SET t.[Name]=s.[Name],t.[Source]=s.[Source] WHEN NOT MATCHED THEN INSERT ([Id],[Name],[Source]) VALUES (s.[Id],s.[Name],s.[Source]);",
            IntegrationSql.Build(d, mssql: true, rows: 1));
        var insert = IntegrationParser.Parse(DbToDb.Replace("\"mode\":\"upsert\",\"keys\":[\"Id\"]", "\"mode\":\"insert\"", StringComparison.Ordinal));
        Assert.Equal("""INSERT INTO "dbo"."Orders" ("Id","Name","Source") VALUES (@p0_0,@p0_1,@p0_2)""", IntegrationSql.Build(insert, false, 1));
    }

    [Theory]
    [InlineData("DateTime", "2024-05-01T10:00:00Z", "2024-05-01T09:59:59Z", true)]
    [InlineData("Int64", "10", "9", true)]
    [InlineData("Int64", "9", "10", false)]
    [InlineData("Decimal", "1.50", "1.5", false)]
    [InlineData("String", "b", "a", true)]
    public void Watermarks_compare_by_declared_type(string type, string a, string b, bool greater)
    {
        Assert.True(Watermarks.TryParse(type, a, out var x)); Assert.True(Watermarks.TryParse(type, b, out var y));
        Assert.Equal(greater, Watermarks.Compare(x!, y!) > 0);
    }
}

/// <summary>Paginated source (GET /items?since=..&amp;page=n, 2 rows per page) and a sink (POST /sink) that records batches.</summary>
internal sealed class FakeIntegrationApi : HttpMessageHandler, IHttpClientFactory
{
    public readonly List<(int Id, string Name, string Changed)> Items = [];
    public readonly List<JsonArray> Batches = [];
    public readonly List<string> Requests = [];
    public TimeSpan Delay { get; init; }
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(Delay, ct);
            var batch = (JsonArray)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            lock (Batches) Batches.Add(batch);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var since = DateTime.Parse(query["since"]!, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var page = int.Parse(query["page"]!);
        var rows = Items.Where(x => DateTime.Parse(x.Changed, null, System.Globalization.DateTimeStyles.AdjustToUniversal) > since)
            .OrderBy(x => x.Changed, StringComparer.Ordinal).Skip((page - 1) * 2).Take(2)
            .Select(x => new JsonObject { ["id"] = x.Id, ["info"] = new JsonObject { ["name"] = x.Name }, ["changed"] = x.Changed });
        var body = new JsonObject { ["data"] = new JsonArray([.. rows]) };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

public sealed partial class StoreTests
{
    private const string ApiToApi = """
        {"source":{"type":"http","connection":"api","path":"/items","queryString":{"since":"{{watermark}}"},"itemsPath":"data",
                   "pagination":{"parameter":"page","startAt":1,"pageSize":2,"maxPages":50}},
         "target":{"type":"http","connection":"api","path":"/sink"},
         "mappings":[{"target":"Id","source":"id","type":"Int64"},{"target":"Name","source":"info.name","transform":"upper"},{"target":"Origin","value":"api"}],
         "batchSize":2,
         "watermark":{"column":"changed","type":"DateTime","initial":"2024-01-01T00:00:00Z"}}
        """;

    private IntegrationRunner IntegrationHarness(FakeIntegrationApi api, OperationOptions? operations = null, TimeSpan? acquireWait = null,
        TimeSpan? lease = null, TimeSpan? renew = null)
    {
        var flows = Options.Create(new FlowOptions { Http = { ["api"] = new HttpConnection { BaseUrl = "https://source.example.com/" } } });
        return new IntegrationRunner(factory, Options.Create(operations ?? new OperationOptions()), new FlowConnectors(api, flows, new FakeMail()),
            Options.Create(new RunnerOptions { JobTimeoutSeconds = 60 }))
        { AcquireWait = acquireWait ?? TimeSpan.Zero, LeaseDuration = lease ?? TimeSpan.FromSeconds(60), RenewInterval = renew ?? TimeSpan.FromSeconds(20) };
    }

    [Fact] public async Task A_retry_waits_for_a_crashed_holders_lease_and_takes_over()
    {
        var api = new FakeIntegrationApi();
        api.Items.Add((1, "a", "2024-02-01T00:00:00Z"));
        await using (var db = factory.CreateDbContext())
        {
            // A worker died mid-run: its lease is still valid for a moment and is never renewed again.
            db.Add(new IntegrationState { Name = "items", RunToken = Guid.NewGuid(), RunLeaseUtc = DateTime.UtcNow.AddSeconds(1.5) });
            await db.SaveChangesAsync();
        }
        var result = await IntegrationHarness(api, acquireWait: TimeSpan.FromSeconds(10)).RunAsync("items", IntegrationParser.Parse(ApiToApi), new JobContext(Guid.NewGuid(), "{}", 2), default);
        Assert.Equal(1L, result.RowsWritten);
        Assert.Null((await IntegrationStateOf("items")).RunToken);
    }

    [Fact] public async Task A_long_run_renews_its_lease_and_commits_the_watermark()
    {
        var api = new FakeIntegrationApi { Delay = TimeSpan.FromMilliseconds(700) };
        api.Items.AddRange([(1, "a", "2024-02-01T00:00:00Z"), (2, "b", "2024-02-02T00:00:00Z"), (3, "c", "2024-02-03T00:00:00Z")]);
        // Two batches take about 1.4 s, longer than the 1 s lease: only renewal keeps the run's token valid for the commit.
        var runner = IntegrationHarness(api, lease: TimeSpan.FromSeconds(1), renew: TimeSpan.FromMilliseconds(200));
        var result = await runner.RunAsync("items", IntegrationParser.Parse(ApiToApi), new JobContext(Guid.NewGuid(), "{}", 1), default);
        Assert.Equal(3L, result.RowsWritten);
        Assert.Equal("2024-02-03T00:00:00.0000000Z", (await IntegrationStateOf("items")).Watermark);
    }

    [Fact] public async Task A_source_with_more_pages_than_maxPages_fails_without_moving_the_watermark()
    {
        var api = new FakeIntegrationApi();
        for (var i = 1; i <= 5; i++) api.Items.Add((i, "n" + i, $"2024-02-0{i}T00:00:00Z"));
        var limited = ApiToApi.Replace("\"maxPages\":50", "\"maxPages\":2", StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => IntegrationHarness(api).RunAsync("items", IntegrationParser.Parse(limited), new JobContext(Guid.NewGuid(), "{}", 1), default));
        Assert.Equal("source_page_limit_reached", error.Code);
        Assert.Null((await IntegrationStateOf("items")).Watermark);
    }

    private async Task<IntegrationState> IntegrationStateOf(string name)
    {
        await using var db = factory.CreateDbContext();
        return await db.Set<IntegrationState>().AsNoTracking().SingleAsync(x => x.Name == name);
    }

    [Fact] public async Task Integration_pages_maps_batches_and_advances_the_watermark_incrementally()
    {
        var api = new FakeIntegrationApi();
        api.Items.AddRange([(1, " a ", "2024-02-01T00:00:00Z"), (2, "b", "2024-02-02T00:00:00Z"), (3, "c", "2024-02-03T00:00:00Z")]);
        var runner = IntegrationHarness(api);
        var document = IntegrationParser.Parse(ApiToApi);
        var first = await runner.RunAsync("items", document, new JobContext(Guid.NewGuid(), "{}", 1), default);
        Assert.Equal((3L, 3L, 2), (first.RowsRead, first.RowsWritten, first.Batches));
        Assert.Equal("2024-02-03T00:00:00.0000000Z", first.Watermark);
        Assert.Equal(" A ", api.Batches[0][0]!["Name"]!.GetValue<string>());
        Assert.Equal("api", api.Batches[0][0]!["Origin"]!.GetValue<string>());
        Assert.Equal(3L, api.Batches[1][0]!["Id"]!.GetValue<long>());
        Assert.Contains(api.Requests, r => r.Contains("since=2024-01-01T00%3A00%3A00.0000000Z", StringComparison.Ordinal) && r.Contains("page=1", StringComparison.Ordinal));

        api.Items.Add((4, "d", "2024-02-04T00:00:00Z"));
        api.Batches.Clear();
        var second = await runner.RunAsync("items", document, new JobContext(Guid.NewGuid(), "{}", 1), default);
        Assert.Equal((1L, 1L), (second.RowsRead, second.RowsWritten));
        Assert.Equal(4L, Assert.Single(Assert.Single(api.Batches))!["Id"]!.GetValue<long>());
        var state = await IntegrationStateOf("items");
        Assert.Equal("2024-02-04T00:00:00.0000000Z", state.Watermark);
        Assert.Null(state.RunToken);
        Assert.Equal(1, state.LastRowsWritten);

        // No new rows: nothing is written and the watermark stays put.
        var third = await runner.RunAsync("items", document, new JobContext(Guid.NewGuid(), "{}", 1), default);
        Assert.Equal((0L, 0, "2024-02-04T00:00:00.0000000Z"), (third.RowsRead, third.Batches, third.Watermark));
    }

    [Fact] public async Task Integration_runs_are_exclusive_per_name_and_expired_leases_are_taken_over()
    {
        var api = new FakeIntegrationApi();
        api.Items.Add((1, "a", "2024-02-01T00:00:00Z"));
        var runner = IntegrationHarness(api);
        var document = IntegrationParser.Parse(ApiToApi);
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new IntegrationState { Name = "items", Watermark = "2024-01-15T00:00:00Z", RunToken = Guid.NewGuid(), RunLeaseUtc = DateTime.UtcNow.AddMinutes(5) });
            await db.SaveChangesAsync();
        }
        var busy = await Assert.ThrowsAsync<JobExecutionException>(() => runner.RunAsync("items", document, new JobContext(Guid.NewGuid(), "{}", 1), default));
        Assert.Equal("integration_already_running", busy.Code);
        Assert.Empty(api.Requests);

        await using (var db = factory.CreateDbContext())
            await db.Set<IntegrationState>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RunLeaseUtc, DateTime.UtcNow.AddSeconds(-1)));
        var result = await runner.RunAsync("items", document, new JobContext(Guid.NewGuid(), "{}", 1), default);
        Assert.Equal(1L, result.RowsWritten);
        Assert.Contains(api.Requests, r => r.Contains("since=2024-01-15T00%3A00%3A00.0000000Z", StringComparison.Ordinal)); // Stored watermark wins over the initial value.
        Assert.Null((await IntegrationStateOf("items")).RunToken);
    }

    [Fact] public async Task Integration_failure_keeps_the_watermark_and_releases_the_run()
    {
        var api = new FakeIntegrationApi();
        api.Items.Add((1, "a", "2024-02-01T00:00:00Z"));
        var runner = IntegrationHarness(api);
        var broken = IntegrationParser.Parse(ApiToApi.Replace("\"type\":\"Int64\"", "\"type\":\"Guid\"", StringComparison.Ordinal));
        var e = await Assert.ThrowsAsync<JobExecutionException>(() => runner.RunAsync("items", broken, new JobContext(Guid.NewGuid(), "{}", 1), default));
        Assert.Equal("mapping_conversion_failed_Id", e.Code);
        var state = await IntegrationStateOf("items");
        Assert.Null(state.Watermark);
        Assert.Null(state.RunToken);
    }

    [Fact] public async Task Integration_upgrade_preserves_data_and_is_repeatable()
    {
        await using var db = factory.CreateDbContext();
        db.Add(new IntegrationRecord { Name = "keep", Version = 1, DefinitionJson = ApiToApi, DefinitionHash = "h" });
        db.Add(new IntegrationState { Name = "keep", Watermark = "5" });
        await db.SaveChangesAsync();
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal("5", (await db.Set<IntegrationState>().SingleAsync()).Watermark);
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer()
            ? "DROP TABLE [dbo].[Integrations]; DROP TABLE [dbo].[IntegrationStates]" : "DROP TABLE \"Integrations\"; DROP TABLE \"IntegrationStates\"");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Empty(await db.Set<IntegrationRecord>().ToListAsync());
        db.ChangeTracker.Clear();
        db.Add(new IntegrationRecord { Name = "keep", Version = 1, DefinitionJson = "{}", DefinitionHash = "h" }); await db.SaveChangesAsync();
        db.Add(new IntegrationRecord { Name = "keep", Version = 1, DefinitionJson = "{}", DefinitionHash = "h" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [DatabaseFact("TEST_DATABASE_POSTGRES")] public Task Integration_database_to_database_on_PostgreSQL() => DatabaseIntegration("Postgres", "TEST_DATABASE_POSTGRES");
    [DatabaseFact("TEST_DATABASE_MSSQL")] public Task Integration_database_to_database_on_SQL_Server() => DatabaseIntegration("Mssql", "TEST_DATABASE_MSSQL");

    [DatabaseFact("TEST_DATABASE_POSTGRES")] public Task Upsert_handles_keys_equal_only_under_the_target_collation_on_PostgreSQL() => CaseInsensitiveUpsert("Postgres", "TEST_DATABASE_POSTGRES");
    [DatabaseFact("TEST_DATABASE_MSSQL")] public Task Upsert_handles_keys_equal_only_under_the_target_collation_on_SQL_Server() => CaseInsensitiveUpsert("Mssql", "TEST_DATABASE_MSSQL");

    private async Task CaseInsensitiveUpsert(string provider, string variable)
    {
        var connection = new DatabaseConnection { Provider = provider, ConnectionString = Environment.GetEnvironmentVariable(variable)! };
        var operations = new OperationOptions { Connections = new() { ["db"] = connection } };
        var suffix = Guid.NewGuid().ToString("N")[..10];
        string source = "itg_ci_src_" + suffix, target = "itg_ci_dst_" + suffix, collation = "itg_ci_" + suffix;
        var mssql = provider == "Mssql";
        async Task<object?> Exec(string sql, bool scalar = false)
        {
            await using var c = DatabaseCommands.CreateConnection(connection); await c.OpenAsync();
            await using var command = c.CreateCommand(); command.CommandText = sql;
            return scalar ? await command.ExecuteScalarAsync() : await command.ExecuteNonQueryAsync();
        }
        if (!mssql) await Exec($"CREATE COLLATION {collation} (provider = icu, locale = 'und-u-ks-level2', deterministic = false)");
        var key = mssql ? "varchar(20) COLLATE Latin1_General_100_CI_AS" : $"varchar(20) COLLATE {collation}";
        await Exec($"CREATE TABLE {source} (seq int, code varchar(20), name varchar(20))");
        await Exec($"CREATE TABLE {target} (code {key} PRIMARY KEY, name varchar(20) NOT NULL)");
        try
        {
            // 'A1' and 'a1' differ ordinally, so the batch keeps both, but the target treats them as one key.
            await Exec($"INSERT INTO {source} VALUES (1,'A1','first'),(2,'a1','second'),(3,'B2','other')");
            var definition = IntegrationParser.Parse($$$"""
                {"source":{"type":"database","connection":"db","query":"SELECT code, name FROM {{{source}}} ORDER BY seq"},
                 "target":{"type":"database","connection":"db","table":"{{{target}}}","mode":"upsert","keys":["code"]},
                 "mappings":[{"target":"code","source":"code"},{"target":"name","source":"name"}],"batchSize":10}
                """);
            var result = await IntegrationHarness(new FakeIntegrationApi(), operations).RunAsync("ci", definition, new JobContext(Guid.NewGuid(), "{}", 1), default);
            Assert.Equal(3L, result.RowsWritten);
            Assert.Equal(2, System.Convert.ToInt32(await Exec($"SELECT COUNT(*) FROM {target}", scalar: true)));
            Assert.Equal("second", await Exec($"SELECT name FROM {target} WHERE code = 'a1'", scalar: true));
        }
        finally
        {
            await Exec($"DROP TABLE {source}"); await Exec($"DROP TABLE {target}");
            if (!mssql) await Exec($"DROP COLLATION {collation}");
        }
    }

    private async Task DatabaseIntegration(string provider, string variable)
    {
        var connection = new DatabaseConnection { Provider = provider, ConnectionString = Environment.GetEnvironmentVariable(variable)! };
        var operations = new OperationOptions { Connections = new() { ["src"] = connection, ["dst"] = connection } };
        var suffix = Guid.NewGuid().ToString("N")[..10];
        string source = "itg_src_" + suffix, target = "itg_dst_" + suffix;
        var mssql = provider == "Mssql";
        var time = mssql ? "datetime2" : "timestamptz";
        async Task Exec(string sql)
        {
            await using var c = DatabaseCommands.CreateConnection(connection); await c.OpenAsync();
            await using var command = c.CreateCommand(); command.CommandText = sql; await command.ExecuteNonQueryAsync();
        }
        async Task<List<(long Id, string Name, string Origin)>> Target()
        {
            await using var c = DatabaseCommands.CreateConnection(connection); await c.OpenAsync();
            await using var command = c.CreateCommand(); command.CommandText = $"SELECT order_id, name, origin FROM {target} ORDER BY order_id";
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<(long, string, string)>();
            while (await reader.ReadAsync()) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            return rows;
        }
        await Exec($"CREATE TABLE {source} (id bigint, name varchar(50), updated_at {time})");
        await Exec($"CREATE TABLE {target} (order_id bigint PRIMARY KEY, name varchar(50) NOT NULL, origin varchar(10) NOT NULL, updated_utc {time})");
        try
        {
            // Rows 1 and 2 share a key in one batch: the last version wins instead of failing the upsert.
            await Exec($"INSERT INTO {source} VALUES (1,' alpha ','2024-03-01 10:00:00'),(2,'beta','2024-03-01 11:00:00'),(2,'beta-2','2024-03-01 11:30:00'),(3,'gamma','2024-03-01 12:00:00')");
            var definition = IntegrationParser.Parse($$$"""
                {"source":{"type":"database","connection":"src","query":"SELECT id, name, updated_at FROM {{{source}}} WHERE updated_at > @watermark ORDER BY updated_at"},
                 "target":{"type":"database","connection":"dst","table":"{{{target}}}","mode":"upsert","keys":["order_id"]},
                 "mappings":[{"target":"order_id","source":"id","type":"Int64"},{"target":"name","source":"name","transform":"trim"},
                             {"target":"origin","value":"erp"},{"target":"updated_utc","source":"updated_at","type":"DateTime"}],
                 "batchSize":3,
                 "watermark":{"column":"updated_at","type":"DateTime","initial":"2024-01-01T00:00:00Z"}}
                """);
            var runner = IntegrationHarness(new FakeIntegrationApi(), operations);
            var first = await runner.RunAsync("orders", definition, new JobContext(Guid.NewGuid(), "{}", 1), default);
            Assert.Equal((4L, 2), (first.RowsRead, first.Batches));
            Assert.Equal([(1L, "alpha", "erp"), (2L, "beta-2", "erp"), (3L, "gamma", "erp")], await Target());
            Assert.StartsWith("2024-03-01T12:00:00", first.Watermark);

            await Exec($"INSERT INTO {source} VALUES (1,'alpha-2','2024-03-02 09:00:00'),(4,'delta','2024-03-02 10:00:00')");
            var second = await runner.RunAsync("orders", definition, new JobContext(Guid.NewGuid(), "{}", 1), default);
            Assert.Equal(2L, second.RowsRead);
            Assert.Equal([(1L, "alpha-2", "erp"), (2L, "beta-2", "erp"), (3L, "gamma", "erp"), (4L, "delta", "erp")], await Target());

            // Re-running from an older watermark converges on the same rows (at-least-once reload is safe for upserts).
            await using (var db = factory.CreateDbContext())
                await db.Set<IntegrationState>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Watermark, (string?)null));
            var reload = await runner.RunAsync("orders", definition, new JobContext(Guid.NewGuid(), "{}", 1), default);
            Assert.Equal(6L, reload.RowsRead);
            Assert.Equal(4, (await Target()).Count);
        }
        finally
        {
            await Exec($"DROP TABLE {source}");
            await Exec($"DROP TABLE {target}");
        }
    }
}
