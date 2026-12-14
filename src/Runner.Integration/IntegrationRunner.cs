using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
namespace Runner.Integration;

public static class Watermarks
{
    public static bool TryParse(string type, string? text, out object? value)
    {
        value = null;
        if (text is null) return false;
        var c = CultureInfo.InvariantCulture;
        switch (type)
        {
            case "DateTime" when DateTime.TryParse(text, c, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d): value = DateTime.SpecifyKind(d, DateTimeKind.Utc); return true;
            case "Int64" when long.TryParse(text, NumberStyles.Integer, c, out var l): value = l; return true;
            case "Decimal" when decimal.TryParse(text, NumberStyles.Float, c, out var m): value = m; return true;
            case "String": value = text; return true;
            default: return false;
        }
    }
    public static object? From(string type, object? raw) => raw is null ? null : TryParse(type, Format(raw), out var v) ? v : throw new JobExecutionException("watermark_value_invalid");
    public static string Format(object value) => value switch
    {
        DateTime d => DateTime.SpecifyKind(d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
    public static int Compare(object a, object b) => a switch
    {
        string s => string.CompareOrdinal(s, (string)b),
        _ => ((IComparable)a).CompareTo(b)
    };
}

public sealed record IntegrationRunRequest(string Integration, int Version);
public sealed record IntegrationRunResult(long RowsRead, long RowsWritten, int Batches, string? Watermark);

/// <summary>
/// Extract → map → batch load, ODI style. Each target batch commits in its own target transaction; the watermark
/// advances only after every batch committed, fenced by the per-name run token. A failed run reloads from the
/// previous watermark, so upsert targets converge (at-least-once); insert targets may duplicate on retry.
/// </summary>
public sealed class IntegrationRunner(IDbContextFactory<RunnerDb> factory, IOptions<OperationOptions> operations, FlowConnectors connectors,
    IOptions<RunnerOptions> runner, ClusterClock? clock = null)
{
    private DateTime Now => clock?.UtcNow ?? DateTime.UtcNow;

    public async Task<IntegrationRunResult> RunAsync(string name, IntegrationDocument document, JobContext context, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        if (!await AcquireAsync(name, token, ct)) throw new JobExecutionException("integration_already_running");
        try
        {
            var state = await ReadStateAsync(name, ct);
            object? watermark = null;
            if (document.Watermark is { } w && !Watermarks.TryParse(w.Type, state?.Watermark ?? w.Initial, out watermark))
                throw new JobExecutionException("watermark_value_invalid");
            object? highest = watermark;
            long read = 0, written = 0; var batches = 0;
            var batch = new List<object?[]>(document.BatchSize);
            var load = CreateLoader(document);
            await foreach (var row in ExtractAsync(document, watermark, ct))
            {
                read++;
                if (document.Watermark is { } spec && Watermarks.From(spec.Type, row(spec.Column)) is { } candidate &&
                    (highest is null || Watermarks.Compare(candidate, highest) > 0)) highest = candidate;
                batch.Add(Map(document.Mappings, row));
                if (batch.Count >= load.MaxBatch) { written += await load.WriteAsync(batch, ct); batches++; batch.Clear(); }
            }
            if (batch.Count > 0) { written += await load.WriteAsync(batch, ct); batches++; }
            var mark = highest is null ? null : Watermarks.Format(highest);
            if (!await CommitStateAsync(name, token, document.Watermark?.Type, mark, context.JobId, read, written, ct)) throw new JobExecutionException("integration_run_lease_lost");
            if (context.WriteLogAsync is { } log) await log("Information", $"Integration {name}: read {read}, wrote {written} in {batches} batches; watermark {mark ?? "(none)"}", ct);
            return new(read, written, batches, mark);
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ReleaseAsync(name, token, release.Token);
        }
    }

    // ---- run lease and watermark state (Runner database) ----

    private async Task<bool> AcquireAsync(string name, Guid token, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = Now; var until = now.AddSeconds(runner.Value.JobTimeoutSeconds + 60);
        if (await db.Set<IntegrationState>().Where(x => x.Name == name && (x.RunToken == null || x.RunLeaseUtc <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RunToken, token).SetProperty(x => x.RunLeaseUtc, until), ct) == 1) return true;
        if (await db.Set<IntegrationState>().AnyAsync(x => x.Name == name, ct)) return false;
        db.Add(new IntegrationState { Name = name, RunToken = token, RunLeaseUtc = until });
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateException) { return false; }
    }

    private async Task<IntegrationState?> ReadStateAsync(string name, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<IntegrationState>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct);
    }

    private async Task<bool> CommitStateAsync(string name, Guid token, string? type, string? watermark, Guid jobId, long read, long written, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = Now;
        // The run token fences stale runs; the watermark never moves backwards (another version may have advanced it).
        var state = await db.Set<IntegrationState>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name && x.RunToken == token && x.RunLeaseUtc > now, ct);
        if (state is null) return false;
        var advance = watermark is not null && (state.Watermark is null || WatermarkGreater(type!, watermark, state.Watermark));
        return await db.Set<IntegrationState>().Where(x => x.Name == name && x.RunToken == token && x.RunLeaseUtc > now && x.Watermark == state.Watermark)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Watermark, advance ? watermark : state.Watermark)
                .SetProperty(x => x.WatermarkUpdatedUtc, advance ? now : state.WatermarkUpdatedUtc)
                .SetProperty(x => x.LastJobId, jobId).SetProperty(x => x.LastRowsRead, read).SetProperty(x => x.LastRowsWritten, written)
                .SetProperty(x => x.LastFinishedUtc, now), ct) == 1;
    }

    /// <summary>Compares with the declared type; a stored value that no longer parses (for example after a type change) is replaced.</summary>
    private static bool WatermarkGreater(string type, string candidate, string current) =>
        !Watermarks.TryParse(type, current, out var b) || (Watermarks.TryParse(type, candidate, out var a) && Watermarks.Compare(a!, b!) > 0);

    private async Task ReleaseAsync(string name, Guid token, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Set<IntegrationState>().Where(x => x.Name == name && x.RunToken == token)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RunToken, (Guid?)null).SetProperty(x => x.RunLeaseUtc, (DateTime?)null), ct);
        }
        catch (Exception e) when (e is DbException or OperationCanceledException) { /* lease expiry releases it */ }
    }

    // ---- extract ----

    private delegate object? Row(string path);

    private IAsyncEnumerable<Row> ExtractAsync(IntegrationDocument d, object? watermark, CancellationToken ct) =>
        d.Source.Type == "database" ? ExtractDatabaseAsync(d.Source, watermark, ct) : ExtractHttpAsync(d.Source, watermark, ct);

    private async IAsyncEnumerable<Row> ExtractDatabaseAsync(SourceSpec source, object? watermark, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!operations.Value.Connections.TryGetValue(source.Connection, out var definition)) throw new JobExecutionException("source_connection_not_configured");
        await using var connection = DatabaseCommands.CreateConnection(definition);
        await using var command = connection.CreateCommand();
        command.CommandText = source.Query; command.CommandTimeout = source.TimeoutSeconds;
        if (source.Query!.Contains("@watermark", StringComparison.OrdinalIgnoreCase))
        {
            var p = command.CreateParameter(); p.ParameterName = "@watermark"; p.Value = watermark ?? DBNull.Value;
            if (definition.Provider == "Mssql" && watermark is DateTime) p.DbType = DbType.DateTime2;
            command.Parameters.Add(p);
        }
        DbDataReader reader;
        try { await connection.OpenAsync(ct); reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct); }
        catch (DbException) { throw new JobExecutionException("source_query_failed"); }
        await using (reader)
        {
            var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            while (true)
            {
                try { if (!await reader.ReadAsync(ct)) break; }
                catch (DbException) { throw new JobExecutionException("source_query_failed"); }
                var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < names.Length; i++) values.TryAdd(names[i], await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i));
                yield return path => values.TryGetValue(path, out var v) ? v : null;
            }
        }
    }

    private async IAsyncEnumerable<Row> ExtractHttpAsync(SourceSpec source, object? watermark, [EnumeratorCancellation] CancellationToken ct)
    {
        var mark = watermark is null ? "" : Watermarks.Format(watermark);
        string Fill(string text, bool path = false) => text.Replace("{{watermark}}", path ? Uri.EscapeDataString(mark) : mark, StringComparison.Ordinal);
        var pagination = source.Pagination;
        for (var page = 0; page < (pagination?.MaxPages ?? 1); page++)
        {
            var query = (source.QueryString ?? []).ToDictionary(x => x.Key, x => Fill(x.Value), StringComparer.Ordinal);
            if (pagination is not null)
            {
                query[pagination.Parameter] = (pagination.StartAt + page).ToString(CultureInfo.InvariantCulture);
                if (pagination.SizeParameter is not null) query[pagination.SizeParameter] = pagination.PageSize.ToString(CultureInfo.InvariantCulture);
            }
            var response = await connectors.SendHttpAsync(new HttpCall(source.Connection, "GET", Fill(source.Path!, path: true), query, null), ct);
            if (response["status"]!.GetValue<int>() is < 200 or > 299) throw new JobExecutionException("source_http_status_" + response["status"]);
            var items = source.ItemsPath is null ? response["body"] : JsonPath(response["body"], source.ItemsPath);
            if (items is not JsonArray array) throw new JobExecutionException("source_items_not_array");
            if (array.Count == 0) yield break;
            foreach (var item in array) { var row = item; yield return path => JsonValueOf(JsonPath(row, path)); }
            if (pagination is null) yield break;
        }
    }

    private static JsonNode? JsonPath(JsonNode? node, string path)
    {
        foreach (var part in path.Replace("[", ".[", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries))
            node = part[0] == '[' ? node is JsonArray a && int.Parse(part[1..^1], CultureInfo.InvariantCulture) is var i && i < a.Count ? a[i] : null
                : node is JsonObject o && o.TryGetPropertyValue(part, out var child) ? child : null;
        return node;
    }

    private static object? JsonValueOf(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.TryGetValue<long>(out var l) ? l : decimal.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture),
            JsonValueKind.True => true, JsonValueKind.False => false, _ => null
        },
        _ => node.ToJsonString()
    };

    // ---- transform ----

    private static object?[] Map(IReadOnlyList<ColumnMapping> mappings, Row row)
    {
        var result = new object?[mappings.Count];
        for (var i = 0; i < mappings.Count; i++)
        {
            var m = mappings[i];
            var value = m.Source is not null ? row(m.Source) : JsonValueOf(JsonNode.Parse(m.Value.GetRawText()));
            if (value is string text && m.Transform is { } transform)
                value = transform switch { "trim" => text.Trim(), "upper" => text.ToUpperInvariant(), "lower" => text.ToLowerInvariant(), _ => text };
            result[i] = Convert(value, m.Type, m.Target);
        }
        return result;
    }

    private static object? Convert(object? value, string? type, string column)
    {
        if (value is null || type is null) return value;
        var c = CultureInfo.InvariantCulture;
        try
        {
            return type switch
            {
                "String" => value is string s ? s : Watermarks.Format(value),
                "Int32" => System.Convert.ToInt32(value, c), "Int64" => System.Convert.ToInt64(value, c),
                "Decimal" => System.Convert.ToDecimal(value, c), "Double" => System.Convert.ToDouble(value, c),
                "Boolean" => value is string b ? bool.Parse(b) : System.Convert.ToBoolean(value, c),
                "DateTime" => value is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
                    : DateTime.SpecifyKind(DateTime.Parse(System.Convert.ToString(value, c)!, c, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), DateTimeKind.Utc),
                "Guid" => value is Guid g ? g : Guid.Parse(System.Convert.ToString(value, c)!),
                _ => value
            };
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        { throw new JobExecutionException("mapping_conversion_failed_" + column); }
    }

    // ---- load ----

    private interface ILoader { int MaxBatch { get; } Task<long> WriteAsync(List<object?[]> rows, CancellationToken ct); }

    private ILoader CreateLoader(IntegrationDocument d) => d.Target.Type == "database"
        ? new DatabaseLoader(operations.Value.Connections.TryGetValue(d.Target.Connection, out var c) ? c : throw new JobExecutionException("target_connection_not_configured"), d)
        : new HttpLoader(connectors, d);

    private sealed class HttpLoader(FlowConnectors connectors, IntegrationDocument d) : ILoader
    {
        public int MaxBatch => d.BatchSize;
        public async Task<long> WriteAsync(List<object?[]> rows, CancellationToken ct)
        {
            var body = new JsonArray(rows.Select(r => (JsonNode)new JsonObject(d.Mappings.Select((m, i) =>
                KeyValuePair.Create(m.Target, JsonSerializer.SerializeToNode(r[i])))))
                .ToArray());
            var response = await connectors.SendHttpAsync(new HttpCall(d.Target.Connection, "POST", d.Target.Path!, new Dictionary<string, string>(), body), ct);
            if (response["status"]!.GetValue<int>() is < 200 or > 299) throw new JobExecutionException("target_http_status_" + response["status"]);
            return rows.Count;
        }
    }

    private sealed class DatabaseLoader : ILoader
    {
        private readonly DatabaseConnection connection; private readonly IntegrationDocument d; private readonly bool mssql;
        public DatabaseLoader(DatabaseConnection connection, IntegrationDocument d)
        {
            this.connection = connection; this.d = d; mssql = connection.Provider == "Mssql";
            // Stay under provider parameter limits (SQL Server 2100, PostgreSQL 65535) and SQL Server's 1000-row VALUES limit.
            MaxBatch = Math.Max(1, Math.Min(d.BatchSize, Math.Min(mssql ? 2000 / d.Mappings.Count : 60000 / d.Mappings.Count, 1000)));
        }
        public int MaxBatch { get; }

        public async Task<long> WriteAsync(List<object?[]> rows, CancellationToken ct)
        {
            // An upsert cannot touch the same key twice in one statement: keep the last row per key within the batch.
            if (d.Target.Mode == "upsert")
            {
                var keyIndexes = d.Target.Keys!.Select(k => d.Mappings.ToList().FindIndex(m => m.Target == k)).ToArray();
                rows = rows.Select((r, i) => (r, i)).GroupBy(x => string.Join("\u001f", keyIndexes.Select(k => Watermarks.Format(x.r[k] ?? "\0null"))))
                    .Select(g => g.Last()).OrderBy(x => x.i).Select(x => x.r).ToList();
            }
            await using var db = DatabaseCommands.CreateConnection(connection);
            try
            {
                await db.OpenAsync(ct);
                await using var tx = await db.BeginTransactionAsync(ct);
                await using var command = db.CreateCommand();
                command.Transaction = tx; command.CommandTimeout = 300;
                command.CommandText = IntegrationSql.Build(d, mssql, rows.Count);
                for (var r = 0; r < rows.Count; r++)
                    for (var c = 0; c < d.Mappings.Count; c++)
                    {
                        var p = command.CreateParameter(); p.ParameterName = $"@p{r}_{c}"; p.Value = rows[r][c] ?? DBNull.Value;
                        if (mssql && rows[r][c] is DateTime) p.DbType = DbType.DateTime2; // SqlClient would otherwise round to datetime.
                        command.Parameters.Add(p);
                    }
                await command.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return rows.Count;
            }
            catch (DbException) { throw new JobExecutionException("target_write_failed"); }
        }
    }
}

/// <summary>Multi-row parameterized INSERT / upsert per batch: PostgreSQL ON CONFLICT, SQL Server MERGE WITH (HOLDLOCK). Identifiers are pre-validated.</summary>
public static class IntegrationSql
{
    public static string Quote(string identifier, bool mssql) => mssql ? "[" + identifier + "]" : "\"" + identifier + "\"";
    public static string QuoteTable(string table, bool mssql) => string.Join('.', table.Split('.').Select(x => Quote(x, mssql)));

    public static string Build(IntegrationDocument d, bool mssql, int rows)
    {
        var columns = d.Mappings.Select(m => Quote(m.Target, mssql)).ToArray();
        var values = string.Join(",", Enumerable.Range(0, rows).Select(r => "(" + string.Join(",", Enumerable.Range(0, columns.Length).Select(c => $"@p{r}_{c}")) + ")"));
        var table = QuoteTable(d.Target.Table!, mssql);
        if (d.Target.Mode == "insert") return $"INSERT INTO {table} ({string.Join(",", columns)}) VALUES {values}";
        var keys = d.Target.Keys!.Select(k => Quote(k, mssql)).ToArray();
        var updates = columns.Except(keys).ToArray();
        if (!mssql)
            return $"INSERT INTO {table} ({string.Join(",", columns)}) VALUES {values} ON CONFLICT ({string.Join(",", keys)}) " +
                (updates.Length == 0 ? "DO NOTHING" : "DO UPDATE SET " + string.Join(",", updates.Select(c => $"{c}=EXCLUDED.{c}")));
        var sql = new StringBuilder($"MERGE INTO {table} WITH (HOLDLOCK) AS t USING (VALUES {values}) AS s ({string.Join(",", columns)}) ON ");
        sql.Append(string.Join(" AND ", keys.Select(k => $"t.{k}=s.{k}")));
        if (updates.Length > 0) sql.Append(" WHEN MATCHED THEN UPDATE SET ").Append(string.Join(",", updates.Select(c => $"t.{c}=s.{c}")));
        return sql.Append($" WHEN NOT MATCHED THEN INSERT ({string.Join(",", columns)}) VALUES ({string.Join(",", columns.Select(c => "s." + c))});").ToString();
    }
}

public sealed class IntegrationJobHandler(IDbContextFactory<RunnerDb> factory, IntegrationRunner runner) : IJobHandler
{
    public const string JobType = "runner.integration";
    public string Type => JobType;
    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<IntegrationRunRequest>(context.Payload, JsonSerializerOptions.Web) ?? throw new JobExecutionException("invalid_integration_request");
        await using var db = await factory.CreateDbContextAsync(ct);
        var record = await db.Set<IntegrationRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == request.Integration && x.Version == request.Version, ct)
            ?? throw new JobExecutionException("integration_not_found");
        if (!record.Enabled) throw new JobExecutionException("integration_disabled");
        var result = await runner.RunAsync(record.Name, IntegrationParser.Parse(record.DefinitionJson), context, ct);
        context.ReportResult?.Invoke(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
    }
}
