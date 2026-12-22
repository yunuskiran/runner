using System.Globalization;
using System.Text.Json;
namespace Runner.Engine.Packaging;

/// <summary>
/// The flat JSON Schema subset a package may declare as <c>payloadSchema</c> in its manifest. The dashboard draws a form
/// from it and the server enforces it when a version is pinned. Keywords outside the subset are refused at install, so
/// no part of an accepted schema is silently ignored. Errors name fields, never payload values.
/// </summary>
public sealed class PayloadSchema
{
    public const int MaxProperties = 50, MaxEnumValues = 100, MaxTextLength = 500;
    private static readonly string[] RootKeywords = ["$schema", "type", "title", "description", "properties", "required", "additionalProperties"];
    private static readonly string[] CommonKeywords = ["type", "title", "description", "default", "enum"];
    private readonly Dictionary<string, JsonElement> properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> required = new(StringComparer.Ordinal);
    private readonly bool closed;

    public PayloadSchema(JsonElement schema)
    {
        Require(schema.ValueKind == JsonValueKind.Object && Text(schema, "type") == "object", "the root must have type \"object\"");
        CheckKeywords(schema, RootKeywords, "root");
        CheckTexts(schema, "root");
        if (schema.TryGetProperty("$schema", out var dialect)) Require(dialect.ValueKind == JsonValueKind.String, "'$schema' must be a string");
        if (schema.TryGetProperty("additionalProperties", out var additional))
        {
            Require(additional.ValueKind is JsonValueKind.True or JsonValueKind.False, "'additionalProperties' must be true or false");
            closed = additional.ValueKind == JsonValueKind.False;
        }
        if (schema.TryGetProperty("properties", out var list))
        {
            Require(list.ValueKind == JsonValueKind.Object, "'properties' must be an object");
            foreach (var property in list.EnumerateObject())
            {
                Require(property.Name.Length is > 0 and <= 100 && properties.TryAdd(property.Name, property.Value.Clone()), "property names must be unique and 1–100 characters");
                Require(properties.Count <= MaxProperties, $"at most {MaxProperties} properties");
                CheckProperty(property.Name, property.Value);
            }
        }
        if (schema.TryGetProperty("required", out var names))
        {
            Require(names.ValueKind == JsonValueKind.Array, "'required' must be an array");
            foreach (var name in names.EnumerateArray())
                Require(name.ValueKind == JsonValueKind.String && properties.ContainsKey(name.GetString()!) && required.Add(name.GetString()!), "'required' must list declared properties once");
        }
    }

    /// <summary>Returns an operator-facing error, or null when the payload object matches.</summary>
    public string? Validate(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return "Payload must be a JSON object";
        foreach (var name in required)
            if (!payload.TryGetProperty(name, out _)) return $"Payload field '{name}' is required";
        foreach (var field in payload.EnumerateObject())
        {
            if (!properties.TryGetValue(field.Name, out var rule))
            {
                if (closed) return "Payload has a field that the plugin does not declare";
                continue;
            }
            if (Mismatch(rule, field.Value) is { } error) return $"Payload field '{field.Name}' {error}";
        }
        return null;
    }

    private static void CheckProperty(string name, JsonElement rule)
    {
        Require(rule.ValueKind == JsonValueKind.Object, $"property '{name}' must be an object");
        var type = Text(rule, "type");
        string[] extra = type switch
        {
            "string" => ["format", "minLength", "maxLength"],
            "integer" or "number" => ["minimum", "maximum"],
            "boolean" => [],
            _ => throw new PackageException($"Invalid payloadSchema: property '{name}' needs type string, integer, number or boolean")
        };
        CheckKeywords(rule, [.. CommonKeywords, .. extra], name);
        CheckTexts(rule, name);
        if (rule.TryGetProperty("format", out var format))
            Require(format.ValueKind == JsonValueKind.String && format.GetString() is "date" or "date-time", $"property '{name}' supports format date or date-time");
        foreach (var key in new[] { "minLength", "maxLength" })
            if (rule.TryGetProperty(key, out var length)) Require(length.ValueKind == JsonValueKind.Number && length.TryGetInt32(out var n) && n >= 0, $"property '{name}': '{key}' must be a whole number");
        foreach (var key in new[] { "minimum", "maximum" })
            if (rule.TryGetProperty(key, out var bound)) Require(bound.ValueKind == JsonValueKind.Number && bound.TryGetDecimal(out _), $"property '{name}': '{key}' must be a number");
        Require(Bound(rule, "minimum") is not { } low || Bound(rule, "maximum") is not { } high || low <= high, $"property '{name}': minimum exceeds maximum");
        Require(Bound(rule, "minLength") is not { } shortest || Bound(rule, "maxLength") is not { } longest || shortest <= longest, $"property '{name}': minLength exceeds maxLength");
        if (rule.TryGetProperty("enum", out var values))
        {
            Require(values.ValueKind == JsonValueKind.Array && values.GetArrayLength() is > 0 and <= MaxEnumValues, $"property '{name}': 'enum' needs 1–{MaxEnumValues} values");
            Require(type != "boolean" && values.EnumerateArray().All(x => HasType(type!, x)), $"property '{name}': 'enum' values must match the type");
        }
        if (rule.TryGetProperty("default", out var fallback)) Require(Mismatch(rule, fallback) is null, $"property '{name}': 'default' does not match the property");
    }

    private static string? Mismatch(JsonElement rule, JsonElement value)
    {
        var type = Text(rule, "type")!;
        if (!HasType(type, value)) return type == "integer" ? "must be a whole number" : $"must be a {type}";
        if (rule.TryGetProperty("enum", out var allowed) && !allowed.EnumerateArray().Any(x => JsonElement.DeepEquals(x, value))) return "must be one of the declared values";
        if (type == "string")
        {
            var text = value.GetString()!;
            if (Bound(rule, "minLength") is { } shortest && text.Length < shortest) return $"must have at least {shortest} characters";
            if (Bound(rule, "maxLength") is { } longest && text.Length > longest) return $"must have at most {longest} characters";
            if (Text(rule, "format") is { } format && !(format == "date"
                ? DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                : value.TryGetDateTimeOffset(out _) && text.Contains('T'))) return format == "date" ? "must be a date (yyyy-MM-dd)" : "must be an ISO 8601 date and time";
        }
        else if (type is "integer" or "number")
        {
            var number = value.GetDecimal();
            if (Bound(rule, "minimum") is { } low && number < low) return $"must be at least {low.ToString(CultureInfo.InvariantCulture)}";
            if (Bound(rule, "maximum") is { } high && number > high) return $"must be at most {high.ToString(CultureInfo.InvariantCulture)}";
        }
        return null;
    }

    private static bool HasType(string type, JsonElement value) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
        _ => value.ValueKind is JsonValueKind.True or JsonValueKind.False
    };
    private static decimal? Bound(JsonElement rule, string key) => rule.TryGetProperty(key, out var value) ? value.GetDecimal() : null;
    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static void CheckKeywords(JsonElement element, string[] allowed, string where)
    {
        foreach (var keyword in element.EnumerateObject())
            Require(allowed.Contains(keyword.Name, StringComparer.Ordinal), $"keyword '{keyword.Name}' is not supported at '{where}'");
    }
    private static void CheckTexts(JsonElement element, string where)
    {
        foreach (var key in new[] { "title", "description" })
            if (element.TryGetProperty(key, out var text)) Require(text.ValueKind == JsonValueKind.String && text.GetString()!.Length <= MaxTextLength, $"'{key}' at '{where}' must be text of at most {MaxTextLength} characters");
    }
    private static void Require(bool ok, string message) { if (!ok) throw new PackageException("Invalid payloadSchema: " + message); }
}
