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
/// <param name="Output">Optional template evaluated when the run succeeds; a parent flow reads it from its child step.</param>
public sealed record FlowDocument(IReadOnlyList<FlowAction> Actions, bool Checkpoints, JsonNode? Output = null)
{
    public IEnumerable<FlowAction> All() => FlowAction.Flatten(Actions);
}

/// <summary>
/// One action. <see cref="Settings"/> holds the raw JSON object; string values may contain <c>{{ expression }}</c>
/// templates evaluated against <c>input</c>, <c>actions</c>, <c>item</c>, <c>index</c> and <c>run</c>.
/// </summary>
public sealed record FlowAction(string Name, string Type, JsonObject Settings, IReadOnlyList<FlowAction> Actions, IReadOnlyList<FlowAction> Else)
{
    /// <summary>Further nested lists: scope <c>catch</c>/<c>finally</c>, switch cases and default, parallel branches. Keys appear in checkpoint paths.</summary>
    public IReadOnlyList<FlowBranch> Branches { get; init; } = [];
    public IEnumerable<FlowAction> Nested => Actions.Concat(Else).Concat(Branches.SelectMany(x => x.Actions));
    public IReadOnlyList<FlowAction> Branch(string key) => Branches.FirstOrDefault(x => x.Key == key)?.Actions ?? [];
    public static IEnumerable<FlowAction> Flatten(IEnumerable<FlowAction> actions) => actions.SelectMany(x => Flatten(x.Nested).Prepend(x));
}

public sealed record FlowBranch(string Key, IReadOnlyList<FlowAction> Actions);

/// <summary>Retry policy of one step: <c>{ count, interval, type: fixed|exponential, maxInterval }</c>, in seconds.</summary>
public sealed record FlowRetry(int Count, int Interval, bool Exponential, int MaxInterval)
{
    /// <summary>Longer waits suspend the job instead of holding a worker slot.</summary>
    public const int InProcessSeconds = 30;
    public static readonly string[] Types = ["http", "database", "mail", "dbqueue"];
    public double Seconds(int retry) => Math.Min(MaxInterval, Exponential ? Interval * Math.Pow(2, retry - 1) : Interval);
    public bool Suspends => Seconds(Count) > InProcessSeconds;

    public static FlowRetry? Of(FlowAction action)
    {
        if (action.Settings["retry"] is not JsonObject r) return null;
        int Number(string key, int fallback) => r[key]?.GetValue<int>() ?? fallback;
        return new(Number("count", 3), Number("interval", 10), r["type"]?.GetValue<string>() == "exponential", Number("maxInterval", 3600));
    }
}

public sealed class FlowValidationException(string message) : Exception(message);

public static partial class FlowParser
{
    public const int MaxActions = 200, MaxDepth = 4, MaxDefinitionBytes = 256 * 1024,
        MaxDelaySeconds = 31 * 86400, MaxCases = 20, MaxBranches = 10, MaxSignals = 10;
    public static readonly string[] ActionTypes = ["http", "database", "mail", "compose", "condition", "foreach", "fail", "dbqueue",
        "delay", "scope", "switch", "parallel", "variable", "wait", "flow"];
    private static readonly string[] Containers = ["condition", "foreach", "scope", "switch", "parallel"];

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
        List<FlowAction> parsed;
        try { parsed = ParseList(actions, 1, ref count, new HashSet<string>(StringComparer.Ordinal)); }
        catch (Exception e) when (e is InvalidOperationException or FormatException) { throw new FlowValidationException("A setting has the wrong JSON type"); }
        if (parsed.Count == 0) throw new FlowValidationException("Flow needs at least one action");
        var checkpoints = obj["checkpoints"] is not JsonValue flag || flag.GetValueKind() != JsonValueKind.False;
        var document = new FlowDocument(parsed, checkpoints, obj["output"]);
        ValidateDurability(document);
        return document;
    }

    /// <summary>True when the step can give its worker slot back and continue later, possibly on another node.</summary>
    public static bool Suspends(FlowAction action) => action.Type is "delay" or "wait" or "flow" || FlowRetry.Of(action) is { Suspends: true };

    private static void ValidateDurability(FlowDocument flow)
    {
        if (flow.All().FirstOrDefault(Suspends) is { } waiting)
        {
            if (!flow.Checkpoints) throw new FlowValidationException($"Action '{waiting.Name}' can suspend the run. Suspend points need checkpoints");
            // Message locks belong to one attempt and are released when it suspends.
            if (flow.All().Any(x => x.Type == "dbqueue" && x.Settings["operation"]!.GetValue<string>() == "receive"))
                throw new FlowValidationException($"Action '{waiting.Name}' can suspend the run, which a flow with a dbqueue receive cannot do; start a flow per message with a topic subscription instead");
        }
        var signals = new HashSet<string>(StringComparer.Ordinal);
        Walk(flow.Actions, concurrent: false, looped: false);

        void Walk(IEnumerable<FlowAction> actions, bool concurrent, bool looped)
        {
            foreach (var a in actions)
            {
                // Replay recomputes variables in order, so writes need one defined order.
                if (concurrent && a.Type == "variable") throw new FlowValidationException($"Action '{a.Name}': variables cannot be written inside parallel or a foreach with concurrency above 1");
                if (a.Type == "wait")
                {
                    if (looped) throw new FlowValidationException($"Action '{a.Name}': wait cannot be inside foreach because a signal belongs to the whole run; use a child flow per item");
                    foreach (var signal in SignalNames(a)) if (!signals.Add(signal)) throw new FlowValidationException($"Action '{a.Name}': signal '{signal}' is already awaited by another step");
                }
                var loop = a.Type == "foreach";
                Walk(a.Nested, concurrent || a.Type == "parallel" || (loop && (a.Settings["concurrency"]?.GetValue<int>() ?? 1) > 1), looped || loop);
            }
        }
    }

    public static string[] SignalNames(FlowAction wait) => wait.Settings["signals"] is JsonArray list
        ? [.. list.Select(x => x!.GetValue<string>())] : wait.Settings["signal"] is { } one ? [one.GetValue<string>()] : [];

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
            var otherwise = action["else"] is JsonArray alternative ? ParseList(alternative, depth + 1, ref count, names) : [];
            var branches = new List<FlowBranch>();
            foreach (var key in new[] { "catch", "finally", "default" })
                if (action[key] is JsonArray list) branches.Add(new(key, ParseList(list, depth + 1, ref count, names)));
            foreach (var (key, prefix, limit) in new[] { ("cases", "case", MaxCases), ("branches", "b", MaxBranches) })
            {
                if (action[key] is not JsonArray list) continue;
                if (list.Count > limit) throw new FlowValidationException($"Action '{name}': at most {limit} {key}");
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is not JsonObject item || item["actions"] is not JsonArray steps) throw new FlowValidationException($"Action '{name}': every entry of '{key}' needs an 'actions' array");
                    branches.Add(new($"{prefix}{i}", ParseList(steps, depth + 1, ref count, names)));
                }
            }
            var parsed = new FlowAction(name, type, action, children, otherwise) { Branches = branches };
            ValidateAction(parsed);
            result.Add(parsed);
        }
        return result;
    }

    private static void ValidateAction(FlowAction a)
    {
        string? Text(string key) => a.Settings[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        void Require(bool ok, string message) { if (!ok) throw new FlowValidationException($"Action '{a.Name}': {message}"); }
        int? Whole(string key) => a.Settings[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;
        if (a.Settings["retry"] is { } retry)
        {
            Require(FlowRetry.Types.Contains(a.Type) && (a.Type != "dbqueue" || Text("operation") == "send"), "'retry' works on http, database, mail and dbqueue send");
            Require(retry is JsonObject && FlowRetry.Of(a) is { Count: >= 1 and <= 10, Interval: >= 1 and <= 86400, MaxInterval: >= 1 and <= 86400 } &&
                (retry["type"]?.GetValue<string>() ?? "fixed") is "fixed" or "exponential", "'retry' needs count 1–10, interval and maxInterval 1–86400 seconds, and type fixed or exponential");
        }
        switch (a.Type)
        {
            case "delay":
                Require(a.Settings.ContainsKey("seconds") != a.Settings.ContainsKey("until"), "needs either 'seconds' or 'until'");
                Require(!a.Settings.ContainsKey("seconds") || Whole("seconds") is >= 1 and <= MaxDelaySeconds, $"'seconds' must be 1–{MaxDelaySeconds}");
                Require(!a.Settings.ContainsKey("until") || Text("until") is { Length: > 0 }, "'until' must be an ISO 8601 time or a template");
                break;
            case "scope":
                Require(a.Actions.Count > 0, "needs nested 'actions'");
                Require(a.Branch("catch").Count + a.Branch("finally").Count > 0, "needs 'catch' or 'finally'");
                break;
            case "switch":
                Require(a.Settings.ContainsKey("on"), "'on' is required");
                Require(a.Settings["cases"] is JsonArray { Count: > 0 } cases && cases.All(x => ((JsonObject)x!).ContainsKey("value")), $"needs 1–{MaxCases} 'cases', each with 'value' and 'actions'");
                break;
            case "parallel":
                Require(a.Branches.Count is >= 2 and <= MaxBranches && a.Branches.All(x => x.Actions.Count > 0), $"needs 2–{MaxBranches} 'branches' with actions");
                break;
            case "variable":
                Require(Text("op") is "init" or "set" or "increment" or "append", "op must be init, set, increment or append");
                Require(Text("variable") is { } variable && ActionName().IsMatch(variable), "'variable' must be an identifier");
                Require(Text("op") == "increment" || a.Settings.ContainsKey("value"), "'value' is required");
                Require(Text("op") != "increment" || Text("value") is not { } by || by.Contains("{{", StringComparison.Ordinal) ||
                    decimal.TryParse(by, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _), "increment needs a number or a template");
                break;
            case "wait":
                Require(a.Settings["signals"] is null or JsonArray && SignalNames(a) is { Length: >= 1 and <= MaxSignals } waited && waited.All(ActionName().IsMatch), $"'signal' (or 'signals', 1–{MaxSignals}) must be identifiers");
                Require(!a.Settings.ContainsKey("timeoutSeconds") || Whole("timeoutSeconds") is >= 1 and <= MaxDelaySeconds, $"'timeoutSeconds' must be 1–{MaxDelaySeconds}");
                Require((Text("onTimeout") ?? "fail") is "fail" or "continue", "'onTimeout' must be fail or continue");
                break;
            case "flow":
                Require(Text("flow") is { } child && FlowName().IsMatch(child) && Whole("version") is >= 1, "'flow' and 'version' pin a registered flow version");
                Require(a.Settings["input"] is null or JsonObject, "'input' must be an object");
                Require(!a.Settings.ContainsKey("maxAttempts") || Whole("maxAttempts") is >= 1 and <= 20, "'maxAttempts' must be 1–20");
                break;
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
        }
        // A list the step type never runs would be silently dead, so each type accepts only its own lists.
        string[] allowed = a.Type switch { "condition" => ["actions", "else"], "foreach" => ["actions"], "scope" => ["actions", "catch", "finally"], "switch" => ["cases", "default"], "parallel" => ["branches"], _ => [] };
        foreach (var key in new[] { "actions", "else", "catch", "finally", "cases", "default", "branches" })
            if (a.Settings[key] is JsonArray { Count: > 0 } && !allowed.Contains(key))
                throw new FlowValidationException(Containers.Contains(a.Type) ? $"Action '{a.Name}': {a.Type} does not use '{key}'" : $"Action '{a.Name}': only {string.Join(", ", Containers)} may nest actions");
    }
}
