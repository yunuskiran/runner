using System.Text.Json;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Operations;

public sealed record AcceptTrial(int Revision);
public sealed record SaveApplication(ApplicationDefinition Definition, int Revision = 0);

/// <summary>Admin-only setup: choose a program on the server, see the names of its settings and store the definition.</summary>
public static class ApplicationEndpoints
{
    private const int MaxEntries = 1000, MaxSettings = 300;

    public static void MapApplications(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/applications");
        group.MapGet("/", async (ApplicationCatalog catalog, IOptions<OperationOptions> options, CancellationToken ct) => new
        {
            configured = options.Value.Applications.Keys.Order(StringComparer.Ordinal),
            applications = (await catalog.ListAsync(ct)).Select(x => new { x.Name, x.Revision, definition = JsonSerializer.Deserialize<JsonElement>(x.DefinitionJson), installed = Installed(x.DefinitionJson), kept = Kept(x, options.Value) })
        });
        group.MapGet("/browse", (string? path, ApplicationCatalog catalog, IOptions<OperationOptions> options) =>
        {
            try { return Browse(path, catalog, options.Value) is { } listing ? Results.Ok(listing) : Results.BadRequest(new { error = "This folder is not available" }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return Results.BadRequest(new { error = "Runner's user cannot read this folder" }); }
        });
        group.MapGet("/inspect", (string path, ApplicationCatalog catalog) =>
            Path.IsPathFullyQualified(path) && catalog.Permitted(path) && File.Exists(path) ? Results.Ok(Inspect(path)) : Results.BadRequest(new { error = "The program was not found on this server, or Runner's account may not read it" }));
        // Reads exported Windows tasks and proposes applications and timetables; the dashboard saves the chosen ones one by one.
        group.MapPost("/import", async (HttpRequest request, ApplicationCatalog catalog, IOptions<OperationOptions> options, IOptions<RunnerOptions> runner, CancellationToken ct) =>
        {
            request.HttpContext.Items["RunnerAudit"] = new { action = "read-exported-tasks" };
            if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = TaskImport.MaxLength;
            using var body = new MemoryStream(); await request.Body.CopyToAsync(body, ct);
            var zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : TimeZoneInfo.Local.Id;
            List<ImportedTask> tasks;
            try { tasks = TaskImport.Read(TaskImport.Decode(body.ToArray()), zone, DateTime.Now); }
            catch (FormatException e) { return Results.BadRequest(new { error = e.Message }); }
            return Results.Ok(new { server = Environment.MachineName, timeZone = zone, jobTimeoutSeconds = runner.Value.JobTimeoutSeconds, tasks = Propose(tasks, catalog, options.Value, await catalog.ListAsync(ct)) });
        }).WithMetadata(new RequestSizeLimitAttribute(TaskImport.MaxLength));
        group.MapPut("/{name}", async (string name, SaveApplication input, ApplicationCatalog catalog, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            if (input.Definition is null) return Results.BadRequest(new { error = "The definition is incomplete" });
            if (catalog.Problem(name, input.Definition) is { } error) return Results.BadRequest(new { error });
            http.Items["RunnerAudit"] = new { application = name, action = input.Revision == 0 ? "create" : "edit", input.Revision };
            return Result(await catalog.SaveAsync(name, input.Definition, input.Revision, clock.UtcNow, ct));
        });
        group.MapDelete("/{name}", async (string name, ApplicationCatalog catalog, IOptions<OperationOptions> options, CancellationToken ct) =>
        {
            var change = await catalog.DeleteAsync(name, ProcessJobHandler.JobType, ct);
            if (change == ApplicationChange.Done) new ApplicationVersions(options.Value, name).Clear();
            return Result(change);
        });
        group.MapGet("/{name}/trials", async (string name, ApplicationTrials trials, CancellationToken ct) => await trials.ListAsync(name, ct));
        // The comparison was good: the new version becomes the installed one, and nothing is compared any more.
        group.MapPost("/{name}/trials/accept", async (string name, AcceptTrial input, ApplicationCatalog catalog, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { application = name, action = "use-new-version", input.Revision };
            if (await catalog.FindAsync(name, ct) is not { Trial: { } trial } current) return Results.Conflict(new { error = "No new version is being tried" });
            var next = ApplicationVersions.Move(current, Path.GetDirectoryName(current.FileName)!, Path.GetDirectoryName(trial.FileName)!);
            next.FileName = trial.FileName; next.Trial = null;
            return catalog.Problem(name, next) is { } error ? Results.BadRequest(new { error }) : Result(await catalog.SaveAsync(name, next, input.Revision, clock.UtcNow, ct));
        });
    }

    /// <summary>For operators: a failed job of an application can run again with the version that worked before. Shows no paths.</summary>
    public static void MapPreviousVersions(this RouteGroupBuilder api)
    {
        api.MapGet("/jobs/{id:guid}/previous-version", async (Guid id, IDbContextFactory<RunnerDb> factory, ApplicationCatalog catalog, IOptions<OperationOptions> options, CancellationToken ct) =>
        {
            var kept = await PreviousAsync(id, factory, catalog, options.Value, ct);
            return new { available = kept is not null, version = kept?.Version, workedUtc = kept?.WorkedUtc };
        });
        api.MapPost("/jobs/{id:guid}/previous-version", async (Guid id, IDbContextFactory<RunnerDb> factory, ApplicationCatalog catalog, IOptions<OperationOptions> options, BulkRetryService retries, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { job = id, action = "retry-with-previous-version" };
            if (await PreviousAsync(id, factory, catalog, options.Value, ct) is null) return Results.Conflict(new { error = "This job has not failed, or no earlier version of its program is kept on this server" });
            return await retries.RetryAsync(id, payload => { var json = JsonNode.Parse(payload)!; json["version"] = ProcessRequest.Previous; return json.ToJsonString(RunDates.Readable); }, clock.UtcNow, ct) ? Results.Accepted() : Results.Conflict();
        }).RequireRateLimiting("submission");
    }

    private static async Task<KeptVersion?> PreviousAsync(Guid id, IDbContextFactory<RunnerDb> factory, ApplicationCatalog catalog, OperationOptions options, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var payload = await db.Jobs.AsNoTracking().Where(x => x.Id == id && x.Type == ProcessJobHandler.JobType && x.State == JobState.DeadLetter).Select(x => x.Payload).SingleOrDefaultAsync(ct);
        if (payload is null || JsonSerializer.Deserialize<ProcessRequest>(payload, JsonSerializerOptions.Web) is not { Version: null, TrialOf: null } request || await catalog.FindAsync(request.Application, ct) is not { KeepVersions: not null } definition) return null;
        return await Task.Run(() => new ApplicationVersions(options, request.Application).Previous(ApplicationCommands.Identity(definition, ct)), ct);
    }

    private static object[] Kept(ApplicationRecord record, OperationOptions options) => JsonSerializer.Deserialize<ApplicationDefinition>(record.DefinitionJson, JsonSerializerOptions.Web)!.KeepVersions is null ? []
        : [.. new ApplicationVersions(options, record.Name).List().Select(x => new { x.Version, x.WorkedUtc })];

    private static IResult Result(ApplicationChange change) => change switch
    {
        ApplicationChange.Done => Results.NoContent(),
        ApplicationChange.NotFound => Results.NotFound(),
        ApplicationChange.InUse => Results.Conflict(new { error = "A schedule still runs this application. Delete the schedule first." }),
        ApplicationChange.Configured => Results.Conflict(new { error = "This name is defined in Runner's configuration and cannot be changed here." }),
        ApplicationChange.Full => Results.Conflict(new { error = $"At most {ApplicationCatalog.MaxApplications} applications can be set up here." }),
        _ => Results.Conflict(new { error = "The name is already used, or the application changed. Refresh and retry." })
    };

    private static List<object> Propose(List<ImportedTask> tasks, ApplicationCatalog catalog, OperationOptions options, List<ApplicationRecord> saved)
    {
        var existing = saved.ToDictionary(x => x.Name, x => JsonSerializer.Deserialize<ApplicationDefinition>(x.DefinitionJson, JsonSerializerOptions.Web)!);
        foreach (var (name, definition) in options.Applications) existing[name] = definition;
        var used = existing.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase); var result = new List<object>();
        foreach (var task in tasks)
        {
            // An import that was interrupted, or done twice, uses the application that is already there.
            var same = task.Definition is null ? null : existing.Where(x => x.Value.FileName == task.Definition.FileName && x.Value.WorkingDirectory == task.Definition.WorkingDirectory && x.Value.Arguments.SequenceEqual(task.Definition.Arguments)).Select(x => x.Key).FirstOrDefault();
            var stem = Regex.Replace(string.Concat((task.Name.Length > 0 ? task.Name : Path.GetFileNameWithoutExtension(task.Program)).Normalize(NormalizationForm.FormD).Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).Replace('ı', 'i'), "[^A-Za-z0-9._-]+", "-").Trim('-', '.', '_');
            if (stem.Length == 0) stem = "Task"; if (stem.Length > 58) stem = stem[..58];
            var application = stem; for (var i = 2; same is null && used.Contains(application); i++) application = $"{stem}-{i}";
            application = same ?? application; used.Add(application);
            var problem = task.Problem ?? (same is null ? catalog.Problem(application, task.Definition!) : null);
            if (problem is null && same is null) { task.Definition!.Attach = ApplicationCommands.TargetMajor(task.Definition.FileName) >= 6; existing[application] = task.Definition; }
            result.Add(new { task.Name, task.Enabled, task.Program, application, exists = same is not null, task.Definition, task.TimeoutSeconds, task.MaxAttempts, task.Timetables, task.OverlapPolicy, task.Notes, problem });
        }
        return result;
    }

    private static bool Installed(string json) => File.Exists(JsonSerializer.Deserialize<ApplicationDefinition>(json, JsonSerializerOptions.Web)!.FileName);

    private static object? Browse(string? path, ApplicationCatalog catalog, OperationOptions options)
    {
        var server = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(path))
        {
            var roots = options.ApplicationFolders.Length > 0 ? options.ApplicationFolders
                : OperatingSystem.IsWindows() ? DriveInfo.GetDrives().Where(x => x.IsReady).Select(x => x.Name).ToArray() : ["/"];
            if (roots.Length != 1) return new { server, path = "", parent = (string?)null, folders = roots.Select(x => new { name = x, path = x }), programs = Array.Empty<object>(), truncated = false };
            path = roots[0];
        }
        if (!Path.IsPathFullyQualified(path)) return null;
        var folder = new DirectoryInfo(Path.GetFullPath(path));
        if (!catalog.Permitted(folder.FullName) || !folder.Exists) return null;
        var visible = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        var folders = folder.EnumerateDirectories("*", visible).Take(MaxEntries + 1).ToList();
        var programs = folder.EnumerateFiles("*", visible).Where(IsProgram).Take(MaxEntries + 1).ToList();
        return new
        {
            server, path = folder.FullName,
            // An empty path is the list of drives or allowed folders.
            parent = folder.Parent is { } parent && catalog.Permitted(parent.FullName) ? parent.FullName : OperatingSystem.IsWindows() || options.ApplicationFolders.Length > 1 ? "" : null,
            folders = folders.Take(MaxEntries).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new { name = x.Name, path = x.FullName }),
            programs = programs.Take(MaxEntries).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new { name = x.Name, path = x.FullName }),
            truncated = folders.Count > MaxEntries || programs.Count > MaxEntries
        };
    }

    private static bool IsProgram(FileInfo file) => OperatingSystem.IsWindows() ? file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
        : file.Extension is not (".dll" or ".so" or ".json" or ".pdb" or ".sh") && (file.UnixFileMode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    /// <summary>Setting names only. Values can be secrets and never leave the server.</summary>
    private static object Inspect(string path)
    {
        var folder = Path.GetDirectoryName(path)!; var stem = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
        var runtime = ApplicationCommands.TargetMajor(path);
        var names = new List<string>(); string? file = null, problem = null;
        foreach (var candidate in new[] { Path.Combine(folder, "appsettings.json"), stem + ".dll.config", stem + ".exe.config" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                if (new FileInfo(candidate).Length > 1024 * 1024) { problem = Path.GetFileName(candidate) + " is too large to read"; continue; }
                var found = candidate.EndsWith(".json", StringComparison.Ordinal) ? JsonNames(candidate) : XmlNames(candidate);
                names = found.Where(x => x.Length <= 200 && ApplicationCommands.SettingName().IsMatch(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxSettings).ToList();
                if (names.Count == 0) continue;
                file = Path.GetFileName(candidate); problem = null; break;
            }
            catch (Exception e) when (e is JsonException or XmlException or IOException or UnauthorizedAccessException) { problem = Path.GetFileName(candidate) + " could not be read"; }
        }
        return new
        {
            name = Path.GetFileName(stem), runtime, canAttach = runtime >= 6, settingsFile = file, problem,
            settings = names.Select(x => new { name = x, secret = LooksSecret(x) })
        };
    }

    private static bool LooksSecret(string name) => new[] { "password", "pwd", "secret", "token", "apikey", "api_key", "api-key", "privatekey", "connectionstring", "credential" }
        .Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase));

    private static List<string> JsonNames(string file)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(file), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var names = new List<string>(); Add(json.RootElement, ""); return names;
        void Add(JsonElement element, string prefix)
        {
            if (element.ValueKind == JsonValueKind.Object) foreach (var item in element.EnumerateObject()) Add(item.Value, prefix.Length == 0 ? item.Name : prefix + ":" + item.Name);
            else if (element.ValueKind == JsonValueKind.Array) { var i = 0; foreach (var item in element.EnumerateArray()) Add(item, prefix + ":" + i++); }
            else if (prefix.Length > 0) names.Add(prefix);
        }
    }

    private static List<string> XmlNames(string file)
    {
        using var reader = XmlReader.Create(file, new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XDocument.Load(reader).Root;
        return [.. (root?.Element("appSettings")?.Elements("add") ?? []).Select(x => (string?)x.Attribute("key")).OfType<string>(),
            .. (root?.Element("connectionStrings")?.Elements("add") ?? []).Select(x => (string?)x.Attribute("name")).OfType<string>().Select(x => "ConnectionStrings:" + x)];
    }
}
