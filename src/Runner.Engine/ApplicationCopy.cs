using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
namespace Runner.Engine;

/// <summary>A temporary copy of an application's folder with edited settings. The installed files never change, so runs with
/// different settings may overlap. The copy can hold secrets from the settings file: only the worker's user can read it.</summary>
public sealed class ApplicationCopy : IDisposable
{
    public const long MaxBytes = 1024L * 1024 * 1024; public const int MaxFiles = 20000;
    private readonly string source;
    public string Folder { get; }
    private ApplicationCopy(string source, string folder) { this.source = source; Folder = folder; }

    public static ApplicationCopy Create(string source, string settingsFile, IReadOnlyDictionary<string, JsonElement> settings, CancellationToken ct)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var file = Path.GetFullPath(Path.Combine(source, settingsFile));
        if (Path.GetDirectoryName(source) is null || !Within(source, file) || !File.Exists(file)) throw new JobExecutionException("application_settings_file_missing");
        var folder = Path.Combine(Path.GetTempPath(), "runner-app-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var copy = new ApplicationCopy(source, folder);
        try
        {
            CopyFolder(source, folder, folder, ct);
            try { Edit(Path.Combine(folder, Path.GetRelativePath(source, file)), settings); }
            catch (Exception e) when (e is JsonException or System.Xml.XmlException or InvalidOperationException) { throw new JobExecutionException("application_settings_file_invalid"); }
            return copy;
        }
        catch (Exception e)
        {
            copy.Dispose();
            if (e is IOException or UnauthorizedAccessException) throw new JobExecutionException("application_copy_failed");
            throw;
        }
    }

    /// <param name="except">A folder that is not copied: where the copies are, in case it lies inside the source.</param>
    internal static void CopyFolder(string source, string target, string except, CancellationToken ct)
    {
        long bytes = 0; var files = 0; Copy(source, target);
        void Copy(string from, string to)
        {
            foreach (var item in new DirectoryInfo(from).EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                if (++files > MaxFiles || (bytes += item.Length) > MaxBytes) throw new JobExecutionException("application_folder_too_large");
                var file = Path.Combine(to, item.Name);
                item.CopyTo(file); File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
            foreach (var item in new DirectoryInfo(from).EnumerateDirectories())
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) || item.FullName == except) continue; // a link could lead outside or in a circle
                Copy(item.FullName, Directory.CreateDirectory(Path.Combine(to, item.Name)).FullName);
            }
        }
    }

    internal static bool Within(string folder, string path) => path.StartsWith(folder + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>A path inside the installed folder becomes the same path inside the copy; anything else is returned unchanged.</summary>
    public string Relocate(string value) => Path.IsPathFullyQualified(value) && !value.Contains('\0') && Path.GetFullPath(value) is var path && Within(source, path) ? Path.Combine(Folder, Path.GetRelativePath(source, path)) : value;

    /// <summary>JSON: <c>Section:Key</c>. XML: an appSettings key, or <c>ConnectionStrings:Name</c>.</summary>
    public static void Edit(string file, IReadOnlyDictionary<string, JsonElement> settings)
    {
        if (file.EndsWith(".config", StringComparison.OrdinalIgnoreCase))
        {
            var document = XDocument.Load(file, LoadOptions.PreserveWhitespace);
            var root = document.Root ?? throw new InvalidOperationException();
            foreach (var (name, value) in settings)
            {
                var connection = name.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase);
                var (section, key, content, id) = connection ? ("connectionStrings", "name", "connectionString", name["ConnectionStrings:".Length..]) : ("appSettings", "key", "value", name);
                var parent = root.Element(section);
                if (parent is null) root.Add(parent = new XElement(section));
                var entry = parent.Elements("add").LastOrDefault(x => string.Equals((string?)x.Attribute(key), id, StringComparison.OrdinalIgnoreCase));
                if (entry is null) parent.Add(entry = new XElement("add", new XAttribute(key, id)));
                entry.SetAttributeValue(content, value.ToString());
            }
            document.Save(file);
            return;
        }
        var json = JsonNode.Parse(File.ReadAllText(file), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? throw new InvalidOperationException();
        foreach (var (name, value) in settings)
        {
            var parts = name.Split(':'); JsonNode node = json;
            for (var i = 0; i < parts.Length; i++)
            {
                var last = i == parts.Length - 1;
                if (node is JsonArray list)
                {
                    if (!int.TryParse(parts[i], out var index) || index < 0 || index >= list.Count) throw new InvalidOperationException();
                    if (last) list[index] = Like(list[index], value); else node = list[index] ?? throw new InvalidOperationException();
                    continue;
                }
                var parent = (JsonObject)(node as JsonObject ?? throw new InvalidOperationException());
                var key = parent.Select(x => x.Key).FirstOrDefault(x => x.Equals(parts[i], StringComparison.OrdinalIgnoreCase)) ?? parts[i];
                if (last) parent[key] = Like(parent[key], value);
                else { if (parent[key] is null) parent[key] = new JsonObject(); node = parent[key]!; }
            }
        }
        File.WriteAllText(file, json.ToJsonString(new() { WriteIndented = true }));
    }

    /// <summary>Text for a value that is a number or boolean in the file ("5", "true") keeps the file's type.</summary>
    private static JsonNode? Like(JsonNode? current, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && current?.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            try
            {
                var typed = JsonNode.Parse(value.GetString()!);
                if (typed is JsonValue && (typed.GetValueKind() == JsonValueKind.Number) == (current!.GetValueKind() == JsonValueKind.Number) && typed.GetValueKind() != JsonValueKind.String) return typed;
            }
            catch (JsonException) { }
        return JsonNode.Parse(value.GetRawText());
    }

    public void Dispose()
    {
        // A program the application left running can hold files for a moment (Windows).
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { Directory.Delete(Folder, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
