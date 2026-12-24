using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Runner.Engine;

/// <summary>
/// The file that started a run, as <c>{file:path}</c>, <c>{file:name}</c>, <c>{file:stem}</c> or <c>{file:folder}</c> inside any
/// text value of a schedule's payload. Like <see cref="RunDates"/> it becomes plain text when the job is created.
/// </summary>
public static partial class RunFiles
{
    public static readonly IReadOnlyList<(string Name, string Title)> Names =
        [("path", "Arrived file: full path"), ("name", "Arrived file: name"), ("stem", "Arrived file: name without extension"), ("folder", "Arrived file: folder")];
    private const string Marker = "{file:";

    [GeneratedRegex(@"\{file:([^{}]*)\}")] private static partial Regex Token();

    public static bool Any(string payload) => payload.Contains(Marker, StringComparison.Ordinal);

    /// <summary>Never throws: what cannot be read stays as it is.</summary>
    public static string Resolve(string payload, string path)
    {
        if (!Any(payload)) return payload;
        try { var root = JsonNode.Parse(payload); return RunDates.Walk(root, "", (_, text) => Token().Replace(text, x => Value(x.Groups[1].Value, path) ?? x.Value)) ? root!.ToJsonString(RunDates.Readable) : payload; }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return payload; }
    }

    /// <summary>What is wrong in a payload that is being saved, or null.</summary>
    public static string? Problem(string payload)
    {
        if (!Any(payload)) return null;
        var left = Resolve(payload, Path.Combine(Path.GetTempPath(), "file.txt"));
        return !Any(left) ? null : RunDates.Flatten(left).Any(x => RunDates.IsSql(x.Key) && Any(x.Value)) ? "The name of an arrived file works in a parameter, not in the SQL command itself"
            : "Unknown value of an arrived file; use {file:path}, {file:name}, {file:stem} or {file:folder}";
    }

    private static string? Value(string name, string path) => name switch
    {
        "path" => path, "name" => Path.GetFileName(path), "stem" => Path.GetFileNameWithoutExtension(path), "folder" => Path.GetDirectoryName(path) ?? "", _ => null
    };
}
