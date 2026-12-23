using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Runner.Flows;

/// <summary>
/// Variables visible to one action. Action outputs resolve through the parent chain, so actions inside a foreach
/// see earlier actions of the same item first, then outer actions. Scopes are never shared between items.
/// </summary>
public sealed class FlowScope(JsonNode? input, Guid runId, FlowScope? parentScope = null, JsonNode? itemValue = null, int? itemIndex = null)
{
    public const int MaxVariables = 50, MaxVariableBytes = 64 * 1024;
    private JsonNode? error;
    // One set per run. Validation keeps writes out of concurrent branches, so replay always rebuilds the same values.
    private readonly JsonObject variables = parentScope?.variables ?? [];
    private readonly FlowScope? parent = parentScope;
    private readonly JsonNode? item = itemValue;
    private readonly int? index = itemIndex;
    private ConcurrentDictionary<string, JsonNode?> actions = new(StringComparer.Ordinal); // parallel branches share a scope
    public Guid RunId => runId;
    public FlowScope Child(JsonNode? childItem, int childIndex) => new(input, runId, this, childItem, childIndex);
    /// <summary>The same scope with <c>error</c> visible, for a catch list; its outputs stay visible after the scope.</summary>
    public FlowScope WithError(JsonNode value) => new(input, runId, this) { error = value, actions = actions };

    public JsonNode? WriteVariable(string op, string name, JsonNode? value)
    {
        if (op != "init" && !variables.ContainsKey(name)) throw new FlowValidationException($"Variable '{name}' is not initialized");
        var current = variables[name];
        JsonNode? next;
        switch (op)
        {
            case "increment": 
                try { next = JsonValue.Create(FlowTemplate.Number(current) + FlowTemplate.Number(value ?? JsonValue.Create(1))); break; }
                catch (OverflowException) { throw new FlowValidationException("The number is too large"); }
            case "append" when current is JsonArray list: var copy = (JsonArray)list.DeepClone(); copy.Add(value); next = copy; break;
            case "append" when current is JsonValue text && text.GetValueKind() == JsonValueKind.String: next = JsonValue.Create(text.GetValue<string>() + FlowTemplate.Format(value)); break;
            case "append": throw new FlowValidationException("append needs an array or text variable");
            default: next = value; break;
        }
        variables[name] = next;
        if (variables.Count > MaxVariables || Encoding.UTF8.GetByteCount(variables.ToJsonString()) > MaxVariableBytes)
            throw new Runner.Engine.JobExecutionException("flow_variables_too_large");
        return next?.DeepClone();
    }
    public bool TryGetVariable(string name, out JsonNode? value) => variables.TryGetPropertyValue(name, out value);
    public void Set(string action, JsonNode? output) => actions[action] = output;

    public bool TryGet(string root, out JsonNode? value)
    {
        switch (root)
        {
            case "input": value = input; return true;
            case "run": value = new JsonObject { ["id"] = runId.ToString() }; return true;
            case "error": for (var s = this; s is not null; s = s.parent) if (s.error is not null) { value = s.error; return true; } break;
            case "item": for (var s = this; s is not null; s = s.parent) if (s.index is not null) { value = s.item; return true; } break;
            case "index": for (var s = this; s is not null; s = s.parent) if (s.index is not null) { value = s.index; return true; } break;
        }
        value = null; return false;
    }

    public bool TryGetAction(string name, out JsonNode? value)
    {
        for (var s = this; s is not null; s = s.parent) if (s.actions.TryGetValue(name, out value)) return true;
        value = null; return false;
    }
}

/// <summary>
/// Minimal, non-executable template language: <c>{{ path }}</c>, <c>{{ length(path) }}</c>. Paths use dots and
/// <c>[n]</c> indexes. A string that is exactly one template keeps the JSON type of the value; otherwise values are
/// formatted into the string. There is no code execution, reflection or arbitrary function call.
/// </summary>
public static partial class FlowTemplate
{
    [GeneratedRegex(@"\{\{\s*(.+?)\s*\}\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"^(?:(?<fn>length|string)\((?<path>[^()]+)\)|(?<path>[^()]+))$")] private static partial Regex Expression();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$|^\[\d{1,6}\]$")] private static partial Regex Segment();

    public static JsonNode? Evaluate(JsonNode? node, FlowScope scope, Func<string, string>? encode = null) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Evaluate(p.Value, scope, encode)))),
        JsonArray array => new JsonArray(array.Select(x => Evaluate(x, scope, encode)).ToArray()),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => EvaluateString(value.GetValue<string>(), scope, encode),
        _ => node?.DeepClone()
    };

    public static JsonNode? EvaluateString(string text, FlowScope scope, Func<string, string>? encode = null)
    {
        var matches = Placeholder().Matches(text);
        if (matches.Count == 0) return JsonValue.Create(text);
        if (matches.Count == 1 && matches[0].Length == text.Length && encode is null) return Resolve(matches[0].Groups[1].Value, scope)?.DeepClone();
        var builder = new StringBuilder(); var last = 0;
        foreach (Match match in matches)
        {
            builder.Append(text, last, match.Index - last);
            var formatted = Format(Resolve(match.Groups[1].Value, scope));
            builder.Append(encode is null ? formatted : encode(formatted));
            last = match.Index + match.Length;
        }
        return JsonValue.Create(builder.Append(text, last, text.Length - last).ToString());
    }

    public static string Render(string text, FlowScope scope, Func<string, string>? encode = null) => Format(EvaluateString(text, scope, encode));

    public static string Format(JsonNode? value) => value switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v => v.ToJsonString(),
        _ => value.ToJsonString()
    };

    public static JsonNode? Resolve(string expression, FlowScope scope)
    {
        var parsed = Expression().Match(expression.Trim());
        if (!parsed.Success) throw new FlowValidationException("Unsupported expression");
        var value = ResolvePath(parsed.Groups["path"].Value.Trim(), scope);
        return parsed.Groups["fn"].Value switch
        {
            "length" => value switch { JsonArray a => a.Count, JsonObject o => o.Count, JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length, null => 0,
                _ => throw new FlowValidationException("length() needs an array, object or string") },
            "string" => JsonValue.Create(Format(value)),
            _ => value
        };
    }

    private static JsonNode? ResolvePath(string path, FlowScope scope)
    {
        var segments = Split(path);
        if (segments.Count == 0 || segments.Any(s => !Segment().IsMatch(s))) throw new FlowValidationException("Invalid expression path");
        JsonNode? current; var start = 1;
        if (segments[0] == "actions")
        {
            if (segments.Count < 2 || !scope.TryGetAction(segments[1], out current)) throw new FlowValidationException($"Unknown or not yet executed action in '{path}'");
            start = 2;
        }
        else if (segments[0] == "variables")
        {
            if (segments.Count < 2 || !scope.TryGetVariable(segments[1], out current)) throw new FlowValidationException($"Unknown variable in '{path}'");
            start = 2;
        }
        else if (!scope.TryGet(segments[0], out current)) throw new FlowValidationException($"Unknown expression root in '{path}'");
        for (var i = start; i < segments.Count && current is not null; i++)
        {
            var segment = segments[i];
            current = segment[0] == '[' && current is JsonArray array
                ? int.Parse(segment[1..^1], CultureInfo.InvariantCulture) is var n && n < array.Count ? array[n] : null
                : current is JsonObject obj && obj.TryGetPropertyValue(segment, out var child) ? child : null;
        }
        return current;
    }

    private static List<string> Split(string path)
    {
        var result = new List<string>(); var current = new StringBuilder();
        foreach (var c in path)
        {
            if (c == '.') { if (current.Length > 0) result.Add(current.ToString()); current.Clear(); }
            else if (c == '[') { if (current.Length > 0) result.Add(current.ToString()); current.Clear().Append(c); }
            else if (c == ']') { result.Add(current.Append(c).ToString()); current.Clear(); }
            else current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    public static bool Compare(string op, JsonNode? left, JsonNode? right) => op switch
    {
        "exists" => left is not null,
        "notExists" => left is null,
        "equals" => JsonNode.DeepEquals(Normalize(left), Normalize(right)),
        "notEquals" => !JsonNode.DeepEquals(Normalize(left), Normalize(right)),
        "greaterThan" => Number(left) > Number(right),
        "lessThan" => Number(left) < Number(right),
        "contains" => left switch
        {
            JsonArray a => a.Any(x => JsonNode.DeepEquals(Normalize(x), Normalize(right))),
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Contains(Format(right), StringComparison.Ordinal),
            JsonObject o => o.ContainsKey(Format(right)),
            _ => false
        },
        _ => throw new FlowValidationException("Unknown condition operator")
    };

    // Numbers compare by value whether they arrived as JSON numbers or numeric strings from an API.
    private static JsonNode? Normalize(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? JsonValue.Create(Number(v)) : node;

    internal static decimal Number(JsonNode? node) => node switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n
            : throw new FlowValidationException("The number is too large"),
        JsonValue v when v.GetValueKind() == JsonValueKind.String && decimal.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => throw new FlowValidationException("Comparison needs numeric values")
    };
}
