using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Runner.Flows;

/// <summary>Stored, immutable flow version. Only <see cref="Enabled"/> may change after registration.</summary>
public sealed class FlowRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public string DefinitionJson { get; set; } = "{}";
    public string DefinitionHash { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Parsed flow: an ordered list of named actions, Logic Apps style.</summary>
public sealed record FlowDocument(IReadOnlyList<FlowAction> Actions, bool Checkpoints);

/// <summary>
/// One action. <see cref="Settings"/> holds the raw JSON object; string values may contain <c>{{ expression }}</c>
/// templates evaluated against <c>input</c>, <c>actions</c>, <c>item</c>, <c>index</c> and <c>run</c>.
/// </summary>
public sealed record FlowAction(string Name, string Type, JsonObject Settings, IReadOnlyList<FlowAction> Actions, IReadOnlyList<FlowAction> Else)
{
    /// <summary>switch cases (Key = "case0"…, Value = the case value) and parallel branches (Key = branch name).</summary>
    public IReadOnlyList<FlowBranch> Branches { get; init; } = [];
    /// <summary>scope: steps that run after try and catch, whether or not they failed.</summary>
    public IReadOnlyList<FlowAction> Finally { get; init; } = [];
    /// <summary>Every directly nested step list.</summary>
    public IEnumerable<FlowAction> Children => Actions.Concat(Else).Concat(Finally).Concat(Branches.SelectMany(b => b.Actions));
}

/// <summary>A switch case or a parallel branch.</summary>
public sealed record FlowBranch(string Key, JsonNode? Value, IReadOnlyList<FlowAction> Actions);

public sealed class FlowValidationException(string message) : Exception(message);

public static partial class FlowParser
{
    public const int MaxActions = 200, MaxDepth = 4, MaxSwitchCases = 20, MaxParallelBranches = 10, MaxDefinitionBytes = 256 * 1024;
    public static readonly string[] ActionTypes = ["http", "database", "mail", "compose", "condition", "foreach", "fail", "dbqueue", "delay", "scope", "switch", "parallel", "variable", "wait", "flow"];
    public const int MaxDelaySeconds = 31 * 86400;
    public const int MaxInProcessBackoffSeconds = 30, MaxRetryIntervalSeconds = 86400;

    /// <summary>Back-off before retry <paramref name="n"/> (1-based): fixed, or exponential with ±10% jitter, capped at maxInterval.</summary>
    public static TimeSpan Backoff(JsonObject retry, int n, double random)
    {
        var interval = retry["interval"]!.GetValue<int>();
        if (retry["type"]?.GetValue<string>() != "exponential") return TimeSpan.FromSeconds(interval);
        var cap = retry["maxInterval"]?.GetValue<int>() ?? MaxRetryIntervalSeconds;
        var seconds = Math.Min(cap, interval * Math.Pow(2, n - 1)) * (0.9 + 0.2 * random);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Longest back-off a retry policy can produce, jitter included.</summary>
    public static double MaxBackoffSeconds(JsonObject retry) =>
        Enumerable.Range(1, retry["count"]!.GetValue<int>()).Max(n => Backoff(retry, n, 1).TotalSeconds);

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}$")] public static partial Regex ActionName();
    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_.-]{0,119}$")] public static partial Regex FlowName();
    /// <summary>DbQueue names share the flow-name rule; a queue is always a literal so validation and the designer can see it.</summary>
    public static Regex QueueName() => FlowName();

    public static FlowDocument Parse(string json)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxDefinitionBytes) throw new FlowValidationException("Flow definition exceeds 256 KiB");
        JsonNode? root;
        try { root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException) { throw new FlowValidationException("Flow definition must be valid JSON"); }
        if (root is not JsonObject obj || obj["actions"] is not JsonArray actions) throw new FlowValidationException("Flow definition needs an 'actions' array");
        var count = 0;
        var parsed = ParseList(actions, 1, ref count, new HashSet<string>(StringComparer.Ordinal));
        if (parsed.Count == 0) throw new FlowValidationException("Flow needs at least one action");
        var checkpoints = obj["checkpoints"] is not JsonValue flag || flag.GetValueKind() != JsonValueKind.False;
        var all = Flatten(parsed).ToList();
        CheckVariableWrites(parsed, concurrent: false, topLevel: true);
        // A signal is stored once per run and name, so two waits on one name could not be told apart.
        var signals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var wait in all.Where(x => x.Type == "wait"))
            if (!signals.Add(wait.Settings["signal"]!.GetValue<string>())) throw new FlowValidationException($"Action '{wait.Name}': wait signal names must be unique in the flow");
        if (all.Any(IsSuspendPoint))
        {
            // A suspended run resumes by replaying checkpoints; receive locks do not survive a suspend.
            if (!checkpoints) throw new FlowValidationException("Suspend points need checkpoints: remove \"checkpoints\": false");
            if (all.Any(x => x.Type == "dbqueue" && x.Settings["operation"]?.GetValue<string>() == "receive"))
                throw new FlowValidationException("A flow with a dbqueue receive cannot have suspend points (delay, wait, child flow, long retry)");
        }
        return new FlowDocument(parsed, checkpoints);
    }

    private static List<FlowAction> ParseList(JsonArray array, int depth, ref int count, HashSet<string> names)
    {
        if (depth > MaxDepth) throw new FlowValidationException($"Flow nesting exceeds {MaxDepth} levels");
        var result = new List<FlowAction>();
        foreach (var node in array)
        {
            if (++count > MaxActions) throw new FlowValidationException($"Flow exceeds {MaxActions} actions");
            if (node is not JsonObject action) throw new FlowValidationException("Every action must be an object");
            var name = action["name"]?.GetValue<string>() ?? "";
            var type = action["type"]?.GetValue<string>() ?? "";
            // Names are unique across the whole flow so checkpoint paths and action references are unambiguous.
            if (!ActionName().IsMatch(name) || !names.Add(name)) throw new FlowValidationException($"Action names must be unique identifiers: '{name}'");
            if (!ActionTypes.Contains(type)) throw new FlowValidationException($"Action '{name}' has unknown type '{type}'");
            var children = action["actions"] is JsonArray nested ? ParseList(nested, depth + 1, ref count, names) : [];
            // scope keeps its catch list where condition keeps else; switch keeps default there.
            var otherwiseKey = type switch { "scope" => "catch", "switch" => "default", _ => "else" };
            var otherwise = action[otherwiseKey] is JsonArray alternative ? ParseList(alternative, depth + 1, ref count, names) : [];
            var finallyList = type == "scope" && action["finally"] is JsonArray last ? ParseList(last, depth + 1, ref count, names) : [];
            var branches = new List<FlowBranch>();
            var listKey = type switch { "switch" => "cases", "parallel" => "branches", _ => null };
            if (listKey is not null && action[listKey] is JsonArray list)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is not JsonObject branch || branch["actions"] is not JsonArray steps)
                        throw new FlowValidationException($"Action '{name}': every {(type == "switch" ? "case" : "branch")} needs an 'actions' array");
                    var key = type == "switch" ? $"case{i}" : branch["name"]?.GetValue<string>() ?? "";
                    if (!ActionName().IsMatch(key) || !keys.Add(key)) throw new FlowValidationException($"Action '{name}': branch names must be unique identifiers");
                    if (type == "switch" && !branch.ContainsKey("value")) throw new FlowValidationException($"Action '{name}': every case needs a 'value'");
                    branches.Add(new FlowBranch(key, branch["value"]?.DeepClone(), ParseList(steps, depth + 1, ref count, names)));
                }
            }
            var parsed = new FlowAction(name, type, action, children, otherwise) { Finally = finallyList, Branches = branches };
            ValidateAction(parsed);
            result.Add(parsed);
        }
        return result;
    }

    /// <summary>Every action, nested ones included, in document order.</summary>
    public static IEnumerable<FlowAction> Flatten(IEnumerable<FlowAction> actions) =>
        actions.SelectMany(a => new[] { a }.Concat(Flatten(a.Children)));

    /// <summary>init only at the top level; set/increment/append never inside parallel or a concurrent foreach.</summary>
    private static void CheckVariableWrites(IEnumerable<FlowAction> actions, bool concurrent, bool topLevel)
    {
        foreach (var a in actions)
        {
            if (a.Type == "variable")
            {
                var op = a.Settings["op"]?.GetValue<string>();
                if (op == "init" && !topLevel) throw new FlowValidationException($"Action '{a.Name}': variables are initialized at the top level only");
                if (op != "init" && concurrent) throw new FlowValidationException($"Action '{a.Name}': variables cannot change inside parallel or a foreach with concurrency above 1");
            }
            var inner = concurrent || a.Type == "parallel" || (a.Type == "foreach" && (a.Settings["concurrency"]?.GetValue<int>() ?? 1) > 1);
            CheckVariableWrites(a.Children, inner, topLevel: false);
        }
    }

    /// <summary>Steps that may suspend the job and resume it later by replay.</summary>
    public static bool IsSuspendPoint(FlowAction a) => a.Type is "delay" or "wait" or "flow" ||
        (a.Settings["retry"] is JsonObject retry && MaxBackoffSeconds(retry) > MaxInProcessBackoffSeconds);

    private static void ValidateAction(FlowAction a)
    {
        string? Text(string key) => a.Settings[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        void Require(bool ok, string message) { if (!ok) throw new FlowValidationException($"Action '{a.Name}': {message}"); }
        switch (a.Type)
        {
            case "http":
                Require(Text("connection") is { Length: > 0 }, "'connection' names a configured HTTP connection");
                Require((Text("method") ?? "GET") is "GET" or "POST" or "PUT" or "PATCH" or "DELETE", "method must be GET, POST, PUT, PATCH or DELETE");
                Require(Text("path") is { } path && !path.Contains("://", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal),
                    "'path' must be a relative path under the connection's base address");
                Require(a.Settings["query"] is null or JsonObject, "'query' must be an object");
                break;
            case "database":
                Require(Text("connection") is { Length: > 0 }, "'connection' names a configured Operations database connection");
                // SQL text is never templated; values flow only through parameters.
                Require(Text("commandText") is { Length: > 0 } sql && !sql.Contains("{{", StringComparison.Ordinal), "'commandText' is static SQL; pass values as parameters");
                Require(a.Settings["parameters"] is null or JsonObject, "'parameters' must be an object");
                Require((Text("mode") ?? "execute") is "execute" or "query" or "scalar", "mode must be execute, query or scalar");
                break;
            case "mail":
                Require(Text("connection") is { Length: > 0 }, "'connection' names a configured SMTP connection");
                Require(a.Settings["to"] is JsonArray { Count: > 0 and <= 50 }, "'to' must list 1–50 recipients");
                Require(Text("subject") is not null && Text("body") is not null, "'subject' and 'body' are required");
                break;
            case "compose":
                Require(a.Settings.ContainsKey("value"), "'value' is required");
                break;
            case "condition":
                Require(a.Settings["if"] is JsonObject { } c && c["op"]?.GetValue<string>() is "equals" or "notEquals" or "greaterThan" or "lessThan" or "contains" or "exists" or "notExists",
                    "'if' needs an op: equals, notEquals, greaterThan, lessThan, contains, exists or notExists");
                Require(a.Actions.Count + a.Else.Count > 0, "needs 'actions' or 'else'");
                break;
            case "foreach":
                Require(Text("items") is { Length: > 0 }, "'items' must be an expression that yields an array");
                Require(a.Actions.Count > 0, "needs nested 'actions'");
                Require(a.Settings["concurrency"] is null || (a.Settings["concurrency"]!.GetValueKind() == JsonValueKind.Number && a.Settings["concurrency"]!.GetValue<int>() is >= 1 and <= 20),
                    "'concurrency' must be 1–20");
                break;
            case "dbqueue":
            {
                int? Number(string key) => a.Settings[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;
                bool Absent(string key) => a.Settings[key] is null;
                Require(Text("queue") is { } queue && QueueName().IsMatch(queue), "'queue' names a DbQueue (a literal name, not a template)");
                switch (Text("operation"))
                {
                    case "send":
                        Require(a.Settings.ContainsKey("body"), "'body' is required");
                        Require(a.Settings["properties"] is null or JsonObject, "'properties' must be an object");
                        Require(Absent("delaySeconds") || Number("delaySeconds") is >= 0 and <= 31 * 86400, "'delaySeconds' must be 0–2678400");
                        break;
                    case "receive":
                        Require(Absent("maxMessages") || Number("maxMessages") is >= 1 and <= 100, "'maxMessages' must be 1–100");
                        Require(Absent("maxWaitSeconds") || Number("maxWaitSeconds") is >= 0 and <= 20, "'maxWaitSeconds' must be 0–20");
                        break;
                    case "deadletter":
                        Require(Text("lockToken") is { Length: > 0 }, "'lockToken' is required (for example {{item.lockToken}})");
                        Require(Text("reason") is null or { Length: <= 256 }, "'reason' must be at most 256 characters");
                        break;
                    default:
                        Require(false, "operation must be send, receive or deadletter");
                        break;
                }
                break;
            }
            case "fail":
                Require(Text("code") is { } code && ActionName().IsMatch(code), "'code' must be an identifier");
                break;
            case "variable":
                Require(Text("op") is "init" or "set" or "increment" or "append", "op must be init, set, increment or append");
                Require(Text("variable") is { } variable && ActionName().IsMatch(variable), "'variable' must be an identifier");
                Require(Text("op") is "increment" || a.Settings.ContainsKey("value"), "'value' is required");
                Require(Text("op") is not "increment" || a.Settings["value"] is null || a.Settings["value"]!.GetValueKind() == JsonValueKind.Number ||
                    Text("value")?.Contains("{{", StringComparison.Ordinal) == true, "'value' of increment must be a number or an expression");
                break;
            case "flow":
                Require(Text("flow") is { } child && FlowName().IsMatch(child), "'flow' names a registered flow (a literal name, not a template)");
                Require(a.Settings["version"] is JsonValue pinned && pinned.GetValueKind() == JsonValueKind.Number && pinned.TryGetValue<int>(out var version) && version >= 1, "'version' pins a flow version (1 or higher)");
                Require(a.Settings["input"] is null or JsonObject, "'input' must be an object");
                break;
            case "wait":
                Require(Text("signal") is { } signal && ActionName().IsMatch(signal), "'signal' must be an identifier");
                Require(a.Settings["timeoutSeconds"] is JsonValue timeout && timeout.GetValueKind() == JsonValueKind.Number && timeout.TryGetValue<int>(out var limit) && limit is >= 1 and <= MaxDelaySeconds,
                    $"'timeoutSeconds' must be a number 1–{MaxDelaySeconds}");
                Require(a.Settings["onTimeout"] is null || Text("onTimeout") is "fail" or "continue", "'onTimeout' must be fail or continue");
                break;
            case "delay":
            {
                var seconds = a.Settings["seconds"];
                var until = Text("until");
                Require((seconds is null) != (until is null), "needs exactly one of 'seconds' or 'until'");
                Require(seconds is null || (seconds is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) && n is >= 1 and <= MaxDelaySeconds),
                    $"'seconds' must be a number 1–{MaxDelaySeconds}");
                Require(until is null || until.Length > 0, "'until' must be a time or an expression that yields one");
                break;
            }
        }
        if (a.Settings["retry"] is { } policy)
        {
            Require(a.Type is "http" or "database" or "mail" || (a.Type == "dbqueue" && Text("operation") == "send"), "'retry' applies to http, database, mail and dbqueue send");
            int? Int(string key) => policy[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;
            Require(policy is JsonObject, "'retry' must be an object");
            Require(Int("count") is >= 1 and <= 10, "'retry.count' must be 1–10");
            Require(Int("interval") is >= 1 and <= MaxRetryIntervalSeconds, $"'retry.interval' must be 1–{MaxRetryIntervalSeconds} seconds");
            Require(policy["type"] is null || (policy["type"] is JsonValue t && t.GetValueKind() == JsonValueKind.String && t.GetValue<string>() is "fixed" or "exponential"),
                "'retry.type' must be fixed or exponential");
            Require(policy["maxInterval"] is null || Int("maxInterval") is { } max && max >= Int("interval") && max <= MaxRetryIntervalSeconds,
                "'retry.maxInterval' must be at least 'interval' and at most a day");
        }
        switch (a.Type)
        {
            case "scope":
                Require(a.Actions.Count > 0, "needs 'actions' (the try steps)");
                break;
            case "switch":
                Require(Text("on") is { Length: > 0 }, "'on' must be an expression");
                Require(a.Branches.Count is >= 1 and <= MaxSwitchCases, $"'cases' must list 1–{MaxSwitchCases} cases");
                Require(a.Branches.All(b => b.Actions.Count > 0), "every case needs at least one action");
                break;
            case "parallel":
                Require(a.Branches.Count is >= 2 and <= MaxParallelBranches, $"'branches' must list 2–{MaxParallelBranches} branches");
                Require(a.Branches.All(b => b.Actions.Count > 0), "every branch needs at least one action");
                break;
        }
        if (a.Type is not ("condition" or "foreach" or "scope" or "switch") && (a.Actions.Count > 0 || a.Else.Count > 0))
            throw new FlowValidationException($"Action '{a.Name}': only condition, foreach, scope and switch nest actions");
    }
}
