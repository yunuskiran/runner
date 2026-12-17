using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>
/// Interprets a flow inside one job attempt. Side-effecting leaf actions (http, database, mail) are checkpointed
/// with lease-fenced writes, so a retried attempt replays their recorded outputs instead of repeating them. Containers
/// (condition, foreach) and compose are recomputed deterministically from those outputs. Delivery to external systems
/// remains at least once: a crash between a side effect and its checkpoint repeats that one action.
/// </summary>
public sealed class FlowRunner(FlowConnectors connectors, DatabaseCommands database)
{
    public const int MaxForeachItems = 10000, MaxCheckpointBytes = 256 * 1024;
    private static readonly string[] Checkpointed = ["http", "database", "mail"];

    public async Task<JsonObject> RunAsync(FlowDocument flow, JsonNode? input, JobContext context, CancellationToken ct)
    {
        IReadOnlyDictionary<string, string> saved = flow.Checkpoints && context.LoadCheckpointsAsync is { } load
            ? await load(ct) : new Dictionary<string, string>();
        var run = new Run(flow.Checkpoints ? context.SaveCheckpointAsync : null, saved, context);
        await RunListAsync(flow.Actions, new FlowScope(input, context.JobId), "", run, ct);
        return new JsonObject { ["status"] = "Succeeded", ["executedActions"] = run.Executed, ["replayedActions"] = run.Replayed };
    }

    private sealed class Run(Func<string, string, CancellationToken, Task>? save, IReadOnlyDictionary<string, string> saved, JobContext context)
    {
        private int executed, replayed;
        public int Executed => Volatile.Read(ref executed);
        public int Replayed => Volatile.Read(ref replayed);
        public bool TryReplay(string path, out JsonNode? output)
        {
            output = null;
            if (!saved.TryGetValue(path, out var json)) return false;
            output = JsonNode.Parse(json)?["output"]; Interlocked.Increment(ref replayed); return true;
        }
        public async Task RecordAsync(string path, JsonNode? output, CancellationToken ct)
        {
            Interlocked.Increment(ref executed);
            if (save is null) return;
            var json = new JsonObject { ["output"] = output?.DeepClone() }.ToJsonString();
            if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxCheckpointBytes) throw new JobExecutionException("flow_output_too_large");
            await save(path, json, ct);
        }
        public Task LogAsync(string level, string message, CancellationToken ct) => context.WriteLogAsync?.Invoke(level, message, ct) ?? Task.CompletedTask;
    }

    private async Task RunListAsync(IReadOnlyList<FlowAction> actions, FlowScope scope, string prefix, Run run, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            var path = prefix + action.Name;
            if (Checkpointed.Contains(action.Type) && run.TryReplay(path, out var replayed)) { scope.Set(action.Name, replayed); continue; }
            JsonNode? output;
            try { output = await ExecuteAsync(action, scope, path, run, ct); }
            catch (FlowValidationException e)
            {
                await run.LogAsync("Error", $"Flow action '{path}' failed: {e.Message}", ct);
                throw new JobExecutionException("flow_expression_invalid");
            }
            catch (JobExecutionException e) when (!e.Code.StartsWith("flow_", StringComparison.Ordinal))
            {
                await run.LogAsync("Error", $"Flow action '{path}' failed: {e.Code}", ct);
                throw;
            }
            scope.Set(action.Name, output);
            if (Checkpointed.Contains(action.Type)) await run.RecordAsync(path, output, ct);
        }
    }

    private async Task<JsonNode?> ExecuteAsync(FlowAction action, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        var s = action.Settings;
        string Text(string key, string fallback = "") => s[key]?.GetValue<string>() ?? fallback;
        switch (action.Type)
        {
            case "compose":
                return FlowTemplate.Evaluate(s["value"], scope);
            case "fail":
                await run.LogAsync("Error", $"Flow failed at '{path}' with code {Text("code")}", ct);
                throw new JobExecutionException("flow_fail_" + Text("code"));
            case "condition":
            {
                var test = (JsonObject)s["if"]!;
                var result = FlowTemplate.Compare(test["op"]!.GetValue<string>(), FlowTemplate.Evaluate(test["left"], scope), FlowTemplate.Evaluate(test["right"], scope));
                await RunListAsync(result ? action.Actions : action.Else, scope, path + (result ? ".then." : ".else."), run, ct);
                return new JsonObject { ["result"] = result };
            }
            case "foreach":
            {
                if (FlowTemplate.EvaluateString(Text("items"), scope) is not JsonArray items) throw new JobExecutionException("flow_foreach_items_not_array");
                if (items.Count > MaxForeachItems) throw new JobExecutionException("flow_foreach_too_many_items");
                var concurrency = s["concurrency"]?.GetValue<int>() ?? 1;
                var snapshot = items.Select(x => x?.DeepClone()).ToArray();
                await Parallel.ForEachAsync(Enumerable.Range(0, snapshot.Length), new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                    async (index, token) => await RunListAsync(action.Actions, scope.Child(snapshot[index], index), $"{path}[{index}].", run, token));
                return new JsonObject { ["count"] = snapshot.Length };
            }
            case "http":
            {
                var query = s["query"] is JsonObject q ? q.ToDictionary(x => x.Key, x => FlowTemplate.Format(FlowTemplate.Evaluate(x.Value, scope)), StringComparer.Ordinal)
                    : new Dictionary<string, string>();
                var call = new HttpCall(Text("connection"), Text("method", "GET"), FlowTemplate.Render(Text("path"), scope, Uri.EscapeDataString), query,
                    s["body"] is null ? null : FlowTemplate.Evaluate(s["body"], scope));
                var response = await connectors.SendHttpAsync(call, ct);
                var status = response["status"]!.GetValue<int>();
                var failOnStatus = s["failOnStatus"]?.GetValueKind() != JsonValueKind.False;
                if (failOnStatus && status is < 200 or > 299) throw new JobExecutionException($"http_status_{status}");
                return response;
            }
            case "database":
            {
                var parameters = FlowTemplate.Evaluate(s["parameters"] ?? new JsonObject(), scope)!;
                var types = s["parameterTypes"] is JsonObject t ? t.ToDictionary(x => x.Key, x => x.Value!.GetValue<string>(), StringComparer.Ordinal) : null;
                var request = new DatabaseRequest(Text("connection"), Text("commandText"), JsonSerializer.SerializeToElement(parameters), Text("mode", "execute"),
                    s["timeoutSeconds"]?.GetValue<int>() ?? 30, s["maxRows"]?.GetValue<int>() ?? 100, types);
                var result = await database.RunAsync(request, ct);
                return JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
            }
            case "mail":
            {
                var html = s["html"]?.GetValueKind() == JsonValueKind.True;
                string[] Recipients(string key) => s[key] is JsonArray list ? list.Select(x => FlowTemplate.Format(FlowTemplate.Evaluate(x, scope))).ToArray() : [];
                var request = new MailMessageRequest(Text("connection"), Recipients("to"), Recipients("cc"), FlowTemplate.Render(Text("subject"), scope),
                    FlowTemplate.Render(Text("body"), scope, html ? System.Net.WebUtility.HtmlEncode : null), html, $"{scope.RunId}:{path}");
                await connectors.SendMailAsync(request, ct);
                return new JsonObject { ["sent"] = true, ["recipients"] = request.To.Count + request.Cc.Count };
            }
            default: throw new JobExecutionException("flow_unknown_action");
        }
    }
}

public sealed record FlowRunRequest(string Flow, int Version, JsonElement Input = default);

public sealed class FlowJobHandler(IDbContextFactory<RunnerDb> factory, FlowRunner runner) : IJobHandler
{
    public const string JobType = "runner.flow";
    public string Type => JobType;

    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<FlowRunRequest>(context.Payload, JsonSerializerOptions.Web) ?? throw new JobExecutionException("invalid_flow_request");
        await using var db = await factory.CreateDbContextAsync(ct);
        var record = await db.Set<FlowRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == request.Flow && x.Version == request.Version, ct)
            ?? throw new JobExecutionException("flow_not_found");
        if (!record.Enabled) throw new JobExecutionException("flow_disabled");
        var document = FlowParser.Parse(record.DefinitionJson);
        var input = request.Input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : JsonNode.Parse(request.Input.GetRawText());
        var result = await runner.RunAsync(document, input, context, ct);
        context.ReportResult?.Invoke(result.ToJsonString());
    }
}
