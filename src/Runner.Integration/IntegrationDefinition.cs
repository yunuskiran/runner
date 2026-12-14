using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
namespace Runner.Integration;

/// <summary>Immutable integration version (ODI "mapping" + knowledge-module choice). Only Enabled changes after registration.</summary>
public sealed class IntegrationRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public string DefinitionJson { get; set; } = "{}";
    public string DefinitionHash { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Per-integration-name state shared by all versions: the incremental watermark and a run lease that prevents two
/// overlapping runs (for example a slow run and the next cron occurrence) from loading the same range concurrently.
/// </summary>
public sealed class IntegrationState
{
    public string Name { get; set; } = "";
    public string? Watermark { get; set; }
    public DateTime? WatermarkUpdatedUtc { get; set; }
    public Guid? RunToken { get; set; }
    public DateTime? RunLeaseUtc { get; set; }
    public Guid? LastJobId { get; set; }
    public long LastRowsRead { get; set; }
    public long LastRowsWritten { get; set; }
    public DateTime? LastFinishedUtc { get; set; }
}

public sealed record IntegrationDocument(SourceSpec Source, TargetSpec Target, IReadOnlyList<ColumnMapping> Mappings, int BatchSize = 500, WatermarkSpec? Watermark = null);

/// <summary>Source: a named database connection with a SELECT, or a named HTTP connection returning JSON rows.</summary>
public sealed record SourceSpec(string Type, string Connection, string? Query = null, string? Path = null,
    Dictionary<string, string>? QueryString = null, string? ItemsPath = null, PaginationSpec? Pagination = null, int TimeoutSeconds = 300);

/// <summary>Page-number pagination: adds <c>Parameter</c>=1..n (and optional size parameter) until a page returns no rows.</summary>
public sealed record PaginationSpec(string Parameter = "page", int StartAt = 1, string? SizeParameter = null, int PageSize = 100, int MaxPages = 1000);

/// <summary>Target: a table in a named database connection (insert or upsert), or a JSON POST endpoint per batch.</summary>
public sealed record TargetSpec(string Type, string Connection, string? Table = null, string Mode = "upsert", string[]? Keys = null, string? Path = null);

/// <summary>One target column: a source column/JSON path or a literal constant, an optional transform and target type.</summary>
public sealed record ColumnMapping(string Target, string? Source = null, JsonElement Value = default, string? Transform = null, string? Type = null);

/// <summary>Incremental extraction: the source column whose maximum is remembered, its type and initial value.</summary>
public sealed record WatermarkSpec(string Column, string Type = "DateTime", string Initial = "1970-01-01T00:00:00Z");

public sealed class IntegrationValidationException(string message) : Exception(message);

public static partial class IntegrationParser
{
    public const int MaxDefinitionBytes = 64 * 1024, MaxColumns = 200;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static readonly string[] Transforms = ["trim", "upper", "lower"];
    public static readonly string[] Types = ["String", "Int32", "Int64", "Decimal", "Double", "Boolean", "DateTime", "Guid"];

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_.-]{0,119}$")] public static partial Regex IntegrationName();
    /// <summary>Identifiers are validated and then quoted per provider; they are never taken from job payloads.</summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$")] public static partial Regex Identifier();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}(\.[A-Za-z_][A-Za-z0-9_]{0,127})?$")] public static partial Regex TableName();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}(\.[A-Za-z_][A-Za-z0-9_]{0,127}|\[\d{1,6}\]){0,15}$")] public static partial Regex SourcePath();

    public static IntegrationDocument Parse(string json)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxDefinitionBytes) throw new IntegrationValidationException("Integration definition exceeds 64 KiB");
        IntegrationDocument? document;
        try { document = JsonSerializer.Deserialize<IntegrationDocument>(json, Json); }
        catch (JsonException e) { throw new IntegrationValidationException("Invalid integration definition: " + e.Message.Split(". Path")[0]); }
        if (document?.Source is null || document.Target is null || document.Mappings is null) throw new IntegrationValidationException("Definition needs source, target and mappings");
        Validate(document);
        return document;
    }

    private static void Validate(IntegrationDocument d)
    {
        void Require(bool ok, string message) { if (!ok) throw new IntegrationValidationException(message); }
        var s = d.Source; var t = d.Target;
        Require(s.Type is "database" or "http", "source.type must be database or http");
        Require(!string.IsNullOrWhiteSpace(s.Connection), "source.connection names a configured connection");
        Require(s.TimeoutSeconds is >= 1 and <= 3600, "source.timeoutSeconds must be 1–3600");
        if (s.Type == "database")
            Require(s.Query is { Length: > 0 and <= 32768 }, "source.query is required for a database source (use @watermark for incremental loads)");
        else
        {
            Require(s.Path is { } path && !path.Contains("://", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal), "source.path must be relative to the HTTP connection");
            Require(s.ItemsPath is null || SourcePath().IsMatch(s.ItemsPath), "source.itemsPath must be a dotted JSON path");
            Require(s.Pagination is null || (s.Pagination.PageSize is >= 1 and <= 10000 && s.Pagination.MaxPages is >= 1 and <= 100000 &&
                Identifier().IsMatch(s.Pagination.Parameter) && (s.Pagination.SizeParameter is null || Identifier().IsMatch(s.Pagination.SizeParameter))), "Invalid pagination settings");
        }
        Require(t.Type is "database" or "http", "target.type must be database or http");
        Require(!string.IsNullOrWhiteSpace(t.Connection), "target.connection names a configured connection");
        if (t.Type == "database")
        {
            Require(t.Table is not null && TableName().IsMatch(t.Table), "target.table must be [schema.]table using letters, digits and '_'");
            Require(t.Mode is "insert" or "upsert", "target.mode must be insert or upsert");
            Require(t.Mode == "insert" || (t.Keys is { Length: > 0 and <= 16 } && t.Keys.All(k => d.Mappings.Any(m => m.Target == k))),
                "upsert needs target.keys that are mapped target columns");
        }
        else Require(t.Path is { } p && !p.Contains("://", StringComparison.Ordinal) && !p.StartsWith("//", StringComparison.Ordinal), "target.path must be relative to the HTTP connection");
        Require(d.Mappings.Count is > 0 and <= MaxColumns, $"Define 1–{MaxColumns} column mappings");
        Require(d.Mappings.Select(m => m.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() == d.Mappings.Count, "Target columns must be unique");
        foreach (var m in d.Mappings)
        {
            Require(m.Target is not null && Identifier().IsMatch(m.Target), $"Invalid target column '{m.Target}'");
            Require((m.Source is not null) ^ (m.Value.ValueKind != JsonValueKind.Undefined), $"Column '{m.Target}' needs exactly one of source or value");
            Require(m.Source is null || SourcePath().IsMatch(m.Source), $"Column '{m.Target}' has an invalid source path");
            Require(m.Transform is null || Transforms.Contains(m.Transform), $"Column '{m.Target}' transform must be trim, upper or lower");
            Require(m.Type is null || Types.Contains(m.Type), $"Column '{m.Target}' type must be one of {string.Join(", ", Types)}");
        }
        Require(d.BatchSize is >= 1 and <= 5000, "batchSize must be 1–5000");
        if (d.Watermark is { } w)
        {
            Require(SourcePath().IsMatch(w.Column), "watermark.column must be a source column");
            Require(w.Type is "DateTime" or "Int64" or "Decimal" or "String", "watermark.type must be DateTime, Int64, Decimal or String");
            Require(Watermarks.TryParse(w.Type, w.Initial, out _), "watermark.initial does not match watermark.type");
        }
    }
}
