using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>What the last successful run of a schedule worked with: names, versions and fingerprints, never values.</summary>
public sealed class RunBaseline
{
    public Guid ScheduleId { get; set; }
    public Guid JobId { get; set; }
    public DateTime FinishedUtc { get; set; }
    public string FactsJson { get; set; } = "{}";
}

/// <summary>What was different when a run failed, as sentences.</summary>
public sealed class RunDifference
{
    public Guid JobId { get; set; }
    public Guid ScheduleId { get; set; }
    public DateTime FinishedUtc { get; set; }
    public Guid SinceJobId { get; set; }
    public DateTime SinceUtc { get; set; }
    public string ItemsJson { get; set; } = "[]";
}

/// <param name="SinceUtc">When the schedule last succeeded.</param>
/// <param name="Items">What has changed since then; empty when Runner sees no difference.</param>
public sealed record RunChanges(DateTime SinceUtc, Guid SinceJobId, IReadOnlyList<string> Items)
{
    public static RunChanges From(RunDifference x) => new(x.SinceUtc, x.SinceJobId, UsualRuns.Parse<string[]>(x.ItemsJson) ?? []);
}

/// <summary>Facts about a run and their comparison with the last successful run of the same schedule.</summary>
public static class RunFacts
{
    public const string Server = "server", System = "system", Package = "package", Setup = "setup", Main = "main",
        File = "file:", Version = "version:", Value = "value:", Connection = "connection:";
    public const int MaxFacts = 700, MaxLength = 400;
    private const int MaxNamed = 5;

    public static string Fingerprint(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    public static List<string> Compare(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var items = new List<string>();
        var otherServer = Changed(Server);
        if (otherServer) items.Add($"Ran on another server ({before[Server]} → {after[Server]})");
        if (Changed(Package)) items.Add($"The plugin changed ({before[Package]} → {after[Package]})");
        // Without a report from this run nothing is known about its files.
        if (before.ContainsKey(Main) && after.TryGetValue(Main, out var main)) Files(main);
        if (Changed(Setup)) items.Add("The setup of the application in Runner changed");
        foreach (var name in Names(Connection)) items.Add($"The stored value \"{name}\" was changed");
        var values = Names(Value).ToList();
        items.AddRange(values.Take(MaxNamed).Select(Describe));
        if (values.Count > MaxNamed) items.Add($"{values.Count - MaxNamed} more parameters changed");
        if (!otherServer && Changed(System)) items.Add($"The operating system was updated ({before[System]} → {after[System]})");
        return items;

        bool Changed(string key) => before.TryGetValue(key, out var a) && after.TryGetValue(key, out var b) && a != b;
        IEnumerable<string> Names(string prefix) => before.Keys.Concat(after.Keys).Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).Distinct()
            .Where(x => before.GetValueOrDefault(x) != after.GetValueOrDefault(x)).Select(x => x[prefix.Length..]).Order(StringComparer.Ordinal);

        void Files(string main)
        {
            var changed = Names(File).ToList(); var stem = Stem(main);
            if (!after.ContainsKey(File + main)) { items.Add($"{main} was not found"); return; }
            if (before[Main] != main) items.Add($"Another program was started ({before[Main]} → {main})");
            else if (changed.RemoveAll(x => x == main || (Stem(x) == stem && !Settings(x))) > 0)
            {
                var (old, now) = (before.GetValueOrDefault(Version + main), after.GetValueOrDefault(Version + main));
                items.Add(old is not null && now is not null && old != now ? $"{main} changed ({old} → {now})" : $"{main} changed");
            }
            var settings = changed.Where(Settings).ToList(); var rest = changed.Except(settings).ToList();
            items.AddRange(settings.Take(MaxNamed).Select(File_));
            if (settings.Count > MaxNamed) items.Add($"{settings.Count - MaxNamed} more settings files changed");
            if (rest.Count <= 3) items.AddRange(rest.Select(File_)); else items.Add($"{rest.Count} other program files changed, for example {rest[0]}");
        }
        string File_(string name) => name + (!before.ContainsKey(File + name) ? " is new" : !after.ContainsKey(File + name) ? " is no longer there" : " changed");
    }

    private static string Stem(string name)
    {
        foreach (var end in new[] { ".runtimeconfig.json", ".deps.json", ".dll.config", ".exe.config", ".dll", ".exe" })
            if (name.EndsWith(end, StringComparison.OrdinalIgnoreCase)) return name[..^end.Length].ToLowerInvariant();
        return name.ToLowerInvariant();
    }
    internal static bool Settings(string name) => name.EndsWith(".config", StringComparison.OrdinalIgnoreCase) ||
        (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase));

    private static string Describe(string path) => path switch
    {
        "commandText" => "The SQL command changed",
        "timeoutSeconds" => "The time limit changed",
        "application" => "Another application was chosen",
        "connection" => "Another connection was chosen",
        _ when path.StartsWith("arguments.", StringComparison.Ordinal) => $"Argument {path[10..]} changed",
        _ => $"Parameter {(path.IndexOf('.') is var dot and > 0 && path[..dot] is "settings" or "parameters" ? path[(dot + 1)..] : path)} changed"
    };
}

/// <summary>Versions and fingerprints of a program and the files next to it. Reads only; contents never leave this class.</summary>
public static class ProgramFacts
{
    private const int MaxFiles = 400; private const long MaxHashed = 32 * 1024 * 1024;
    // Unchanged files are not read again: length and time decide, as in a build.
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, string Hash)> Known = new();

    public static Dictionary<string, string> Collect(ApplicationDefinition definition, CancellationToken ct)
    {
        var program = ProgramOf(definition);
        var working = string.IsNullOrEmpty(definition.WorkingDirectory) ? Path.GetDirectoryName(definition.FileName)! : definition.WorkingDirectory;
        // Files named by the fixed arguments: a script, or the library that "dotnet" runs.
        var named = definition.Arguments.Where(x => x.Length > 0 && !x.StartsWith('-')).Select(x => Path.Combine(working, x)).Where(File.Exists).ToList();
        var main = Path.GetFileName(program); var facts = new Dictionary<string, string>(StringComparer.Ordinal) { [RunFacts.Main] = main, [RunFacts.Setup] = RunFacts.Fingerprint(JsonSerializer.Serialize(definition)) };
        var folder = new DirectoryInfo(Path.GetDirectoryName(program)!);
        IEnumerable<FileInfo> files = [new(program), .. named.Select(x => new FileInfo(x))];
        if (definition.SettingsFile.Length > 0) files = files.Append(new FileInfo(Path.Combine(working, definition.SettingsFile)));
        if (folder.Exists) files = files.Concat(folder.EnumerateFiles().Where(x => Relevant(x.Name)).OrderBy(x => x.Name, StringComparer.Ordinal).Take(MaxFiles));
        foreach (var file in files.Where(x => x.Exists))
        {
            ct.ThrowIfCancellationRequested();
            if (!facts.ContainsKey(RunFacts.File + file.Name)) facts[RunFacts.File + file.Name] = Hash(file, ct);
        }
        // An apphost on Linux has no version of its own; its library has.
        foreach (var path in new[] { program, Path.ChangeExtension(program, ".dll"), program + ".dll" })
            if (File.Exists(path) && FileVersionInfo.GetVersionInfo(path).FileVersion is { Length: > 0 } version) { facts[RunFacts.Version + main] = version.Trim(); break; }
        return facts;
    }

    /// <summary>The file that is the program: the library when the definition starts it with <c>dotnet</c>.</summary>
    public static string ProgramOf(ApplicationDefinition definition)
    {
        if (!Path.GetFileNameWithoutExtension(definition.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return definition.FileName;
        var working = string.IsNullOrEmpty(definition.WorkingDirectory) ? Path.GetDirectoryName(definition.FileName)! : definition.WorkingDirectory;
        return definition.Arguments.Where(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(x => Path.Combine(working, x)).FirstOrDefault(File.Exists) ?? definition.FileName;
    }

    private static bool Relevant(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".dll" or ".exe" or ".config" => true,
        // Other JSON files may be data that the application writes itself.
        ".json" => name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) || !RunFacts.Settings(name),
        _ => false
    };

    private static string Hash(FileInfo file, CancellationToken ct)
    {
        if (file.Length > MaxHashed) return "size " + file.Length.ToString(CultureInfo.InvariantCulture);
        if (Known.TryGetValue(file.FullName, out var known) && known.Length == file.Length && known.Written == file.LastWriteTimeUtc) return known.Hash;
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var buffer = new byte[128 * 1024]; int read;
        while ((read = stream.Read(buffer)) > 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
        var result = Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
        if (Known.Count > 10000) Known.Clear();
        Known[file.FullName] = (file.Length, file.LastWriteTimeUtc, result);
        return result;
    }
}

/// <summary><c>run.facts</c>: what an application run worked with, reported by the process that started it.</summary>
public sealed class RunFactsOperation(RunMeasures measures) : IHostOperation
{
    public const string OperationName = "run.facts";
    public string Name => OperationName;
    /// <param name="Uses">Stored values given to the application: <c>secret/NAME</c> or <c>connection/NAME</c>.</param>
    public sealed record Request(Dictionary<string, string>? Facts, string[]? Uses = null);

    public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct)
    {
        Request? request;
        try { request = JsonSerializer.Deserialize<Request>(requestJson, JsonSerializerOptions.Web); } catch (JsonException) { throw new JobExecutionException("invalid_facts"); }
        if (request is null || request.Facts?.Count > RunFacts.MaxFacts || request.Uses?.Length > 32 || request.Uses?.Any(x => x is null || x.Length > 100) == true ||
            request.Facts?.Any(x => x.Key.Length > RunFacts.MaxLength || x.Value is null || x.Value.Length > RunFacts.MaxLength || x.Key.Any(char.IsControl) || x.Value.Any(char.IsControl)) == true) throw new JobExecutionException("invalid_facts");
        measures.Report(call.Job, request.Facts ?? [], request.Uses ?? []);
        return Task.FromResult("{}");
    }
}

/// <summary>
/// Keeps the facts of the last successful run of each schedule, and for a failed attempt what is different from them.
/// Runs in the transaction that completes the job.
/// </summary>
public sealed class RunChangesParticipant(RunMeasures measures) : IJobCompletionParticipant
{
    public bool HasWork(Job job) => measures.Has(job);

    public async Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        if (UsualRuns.ScheduleOf(job) is not { } id || await db.Schedules.AsNoTracking().Where(x => x.Id == id).Select(x => x.Payload).SingleOrDefaultAsync(ct) is not { } template) return;
        var (facts, uses) = measures.ReadFacts(job);
        facts[RunFacts.Server] = Environment.MachineName; facts[RunFacts.System] = RuntimeInformation.OSDescription;
        if (job.PackageId is not null) facts[RunFacts.Package] = $"{job.PackageId} {job.PackageVersion}";
        var planned = RunDates.Flatten(template);
        foreach (var (path, value) in RunDates.Flatten(job.Payload))
            // A date or file that changes with every run is expected to differ.
            if (path != "packageVersion" && !(path == "version" && job.Type == ApplicationTrials.JobType) && path.Length < 300) facts[RunFacts.Value + path] = planned.TryGetValue(path, out var text) && (RunDates.Any(text) || RunFiles.Any(text)) ? RunFacts.Fingerprint(text) : RunFacts.Fingerprint(value);
        if (job.Type == "runner.database" && RunDates.Flatten(job.Payload).TryGetValue("connection", out var used)) uses.Add("connection/" + used.Trim('"'));
        foreach (var use in uses.Distinct())
        {
            var slash = use.IndexOf('/'); var name = use[(slash + 1)..]; var kind = use.StartsWith("secret/", StringComparison.Ordinal) ? ConnectionKinds.Secret : ConnectionKinds.Database;
            // Values from configuration have no row; a change of those needs a restart of Runner anyway.
            if (await db.Connections.Where(x => x.Kind == kind && x.Name == name).Select(x => (int?)x.Revision).SingleOrDefaultAsync(ct) is { } revision)
                facts[RunFacts.Connection + name] = revision.ToString(CultureInfo.InvariantCulture);
        }
        await db.RunDifferences.Where(x => x.JobId == job.Id).ExecuteDeleteAsync(ct);
        if (finalState == JobState.Succeeded) { await KeepAsync(db, id, job.Id, JsonSerializer.Serialize(facts), now, ct); return; }
        if (await db.RunBaselines.AsNoTracking().SingleOrDefaultAsync(x => x.ScheduleId == id, ct) is not { } last) return;
        var items = RunFacts.Compare(UsualRuns.Parse<Dictionary<string, string>>(last.FactsJson) ?? [], facts);
        db.RunDifferences.Add(new RunDifference { JobId = job.Id, ScheduleId = id, FinishedUtc = now, SinceJobId = last.JobId, SinceUtc = last.FinishedUtc, ItemsJson = JsonSerializer.Serialize(items) });
    }

    private static async Task KeepAsync(RunnerDb db, Guid schedule, Guid job, string facts, DateTime now, CancellationToken ct)
    {
        if (await db.RunBaselines.Where(x => x.ScheduleId == schedule).ExecuteUpdateAsync(s => s.SetProperty(x => x.JobId, job).SetProperty(x => x.FinishedUtc, now).SetProperty(x => x.FactsJson, facts), ct) > 0) return;
        await db.SaveChangesAsync(ct); // What others staged must not be lost together with this row.
        var row = db.RunBaselines.Add(new RunBaseline { ScheduleId = schedule, JobId = job, FinishedUtc = now, FactsJson = facts });
        // Two first runs may end together. Saving inside a transaction sets a savepoint, so the job still completes.
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) when (!ct.IsCancellationRequested) { row.State = EntityState.Detached; }
    }
}
