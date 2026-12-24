using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Runner.Engine;

/// <summary>
/// The file that started a run, as <c>{file:path}</c>, <c>{file:name}</c>, <c>{file:stem}</c> or <c>{file:folder}</c>, and for
/// files that arrived together <c>{file:names}</c> or <c>{file:paths}</c>, inside any
/// text value of a schedule's payload. Like <see cref="RunDates"/> it becomes plain text when the job is created.
/// </summary>
public static partial class RunFiles
{
    public static readonly IReadOnlyList<(string Name, string Title)> Names =
        [("path", "Arrived file: full path"), ("name", "Arrived file: name"), ("stem", "Arrived file: name without extension"), ("folder", "Arrived file: folder"),
         ("names", "Arrived files: all names, with ; between them"), ("paths", "Arrived files: all full paths, with ; between them")];
    private const string Marker = "{file:";

    [GeneratedRegex(@"\{file:([^{}]*)\}")] private static partial Regex Token();

    public static bool Any(string payload) => payload.Contains(Marker, StringComparison.Ordinal);

    /// <summary>Never throws: what cannot be read stays as it is.</summary>
    /// <param name="names">The names of all files as JSON when there are several; they share the folder of <paramref name="path"/>.</param>
    public static string Resolve(string payload, string path, string? names = null)
    {
        if (!Any(payload)) return payload;
        try { var root = JsonNode.Parse(payload); return RunDates.Walk(root, "", (_, text) => Token().Replace(text, x => Value(x.Groups[1].Value, path, names) ?? x.Value)) ? root!.ToJsonString(RunDates.Readable) : payload; }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return payload; }
    }

    /// <summary>What is wrong in a payload that is being saved, or null.</summary>
    public static string? Problem(string payload)
    {
        if (!Any(payload)) return null;
        var left = Resolve(payload, Path.Combine(Path.GetTempPath(), "file.txt"));
        return !Any(left) ? null : RunDates.Flatten(left).Any(x => RunDates.IsSql(x.Key) && Any(x.Value)) ? "The name of an arrived file works in a parameter, not in the SQL command itself"
            : "Unknown value of an arrived file; use {file:path}, {file:name}, {file:stem}, {file:folder}, {file:names} or {file:paths}";
    }

    /// <summary>Whether a payload needs the list of files, which must fit into one parameter.</summary>
    internal static bool Lists(string payload) => payload.Contains("{file:names}", StringComparison.Ordinal) || payload.Contains("{file:paths}", StringComparison.Ordinal);

    private static string[] All(string path, string? names) => UsualRuns.Parse<string[]>(names) ?? [Path.GetFileName(path)];

    /// <summary>What the screen shows for a run; null without a file.</summary>
    internal static string? Label(string? path, string? names)
    {
        if (path is null) return null;
        var all = All(path, names);
        return all.Length == 1 ? all[0] : $"{string.Join(", ", all.Take(3))}{(all.Length > 3 ? $" and {all.Length - 3} more" : "")}";
    }

    private static string? Value(string name, string path, string? names) => name switch
    {
        "path" => path, "name" => Path.GetFileName(path), "stem" => Path.GetFileNameWithoutExtension(path), "folder" => Path.GetDirectoryName(path) ?? "",
        "names" => string.Join(';', All(path, names)), "paths" => string.Join(';', All(path, names).Select(x => Path.Combine(Path.GetDirectoryName(path) ?? "", x))), _ => null
    };
}
