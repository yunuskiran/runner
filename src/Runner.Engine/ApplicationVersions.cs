using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>Whether Runner keeps the last working version of a program, and what it does with it.</summary>
public static class KeepVersions
{
    /// <summary>An operator can run a failed job again with it.</summary>
    public const string Button = "Button";
    /// <summary>In addition, a new version that fails is replaced for this run at once.</summary>
    public const string Automatic = "Automatic";
}

/// <param name="Version">The version number of the program file, when it has one.</param>
/// <param name="WorkedUtc">The last time a run with it succeeded.</param>
public sealed record KeptVersion(string Id, string? Version, DateTime WorkedUtc)
{
    public string Title => Version is null ? "the version that last worked on " + WorkedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : "version " + Version;
}

/// <summary>
/// Copies of the last versions of an application that worked, in Runner's own folder on this server. A version is told by the
/// fingerprints of its files (<see cref="ProgramFacts"/>), so replacing the installed files is enough to make a new one.
/// </summary>
public sealed partial class ApplicationVersions
{
    /// <summary>The installed version, once it works, and the one before it.</summary>
    public const int Kept = 2; public const long MaxBytes = 512L * 1024 * 1024;
    private const string Info = "version.json", Program = "program", Temporary = ".new-";
    private readonly string folder;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")] private static partial Regex Plain();

    // A name that is no plain folder name gets a fingerprint; names from configuration may hold anything.
    public ApplicationVersions(OperationOptions options, string application) =>
        folder = Path.Combine(Path.GetFullPath(options.VersionsFolder), Plain().IsMatch(application) ? application : "x." + RunFacts.Fingerprint(application));

    /// <summary>The identity of the files that <see cref="ProgramFacts.Collect"/> found.</summary>
    public static string Identity(IReadOnlyDictionary<string, string> facts) =>
        RunFacts.Fingerprint(string.Join('\n', facts.Where(x => x.Key.StartsWith(RunFacts.File, StringComparison.Ordinal)).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value)));

    /// <summary>Kept versions, the newest first.</summary>
    public List<KeptVersion> List()
    {
        if (!Directory.Exists(folder)) return [];
        var found = new List<KeptVersion>();
        foreach (var path in Directory.EnumerateDirectories(folder))
            try { if (JsonSerializer.Deserialize<KeptVersion>(File.ReadAllText(Path.Combine(path, Info))) is { } kept && kept.Id == Path.GetFileName(path)) found.Add(kept); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { } // It is being written or removed.
        return [.. found.OrderByDescending(x => x.WorkedUtc)];
    }

    /// <summary>The last working version that is not the installed one.</summary>
    public KeptVersion? Previous(string? installed) => List().Find(x => x.Id != installed);

    /// <summary>The same application, started from the kept copy.</summary>
    public ApplicationDefinition Use(ApplicationDefinition definition, KeptVersion kept) => Move(definition, Path.GetDirectoryName(ProgramFacts.ProgramOf(definition))!, Path.Combine(folder, kept.Id, Program));

    /// <summary>A copy of the definition whose paths inside one folder point to the same places in another.</summary>
    public static ApplicationDefinition Move(ApplicationDefinition definition, string from, string to)
    {
        var moved = JsonSerializer.Deserialize<ApplicationDefinition>(JsonSerializer.Serialize(definition))!; from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(from));
        moved.FileName = At(moved.FileName); moved.Arguments = [.. moved.Arguments.Select(At)];
        if (moved.WorkingDirectory.Length > 0) moved.WorkingDirectory = At(moved.WorkingDirectory);
        return moved;
        string At(string value) => !Path.IsPathFullyQualified(value) || value.Contains('\0') ? value : Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)) is var path &&
            path.Equals(from, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? to : ApplicationCopy.Within(from, path) ? Path.Combine(to, Path.GetRelativePath(from, path)) : value;
    }

    /// <summary>Keeps the files a successful run used, unless they are kept already.</summary>
    /// <param name="facts">What was found when the run started: files that were replaced meanwhile are not kept as working.</param>
    /// <returns>What happened, for the job log; null when nothing is worth saying.</returns>
    public string? Keep(ApplicationDefinition definition, IReadOnlyDictionary<string, string> facts, DateTime now, CancellationToken ct)
    {
        var id = Identity(facts); var target = Path.Combine(folder, id);
        var kept = new KeptVersion(id, facts.FirstOrDefault(x => x.Key.StartsWith(RunFacts.Version, StringComparison.Ordinal)).Value, now);
        if (Directory.Exists(target)) { Write(target, kept); return null; }
        var source = Path.GetDirectoryName(ProgramFacts.ProgramOf(definition))!; var size = Size(new DirectoryInfo(source), ct);
        if (size is null) return $"This version was not kept: its folder is larger than {MaxBytes / 1024 / 1024} MB or holds more than {ApplicationCopy.MaxFiles} files";
        Secure(folder); var temporary = Path.Combine(folder, Temporary + Guid.NewGuid().ToString("N"));
        try
        {
            Secure(temporary); ApplicationCopy.CopyFolder(source, Directory.CreateDirectory(Path.Combine(temporary, Program)).FullName, folder, ct);
            if (Identity(ProgramFacts.Collect(Move(definition, source, Path.Combine(temporary, Program)), ct)) != id) return "This version was not kept: its files changed during the run";
            Write(temporary, kept);
            try { Directory.Move(temporary, target); } catch (IOException) when (Directory.Exists(target)) { return null; } // Another run was faster.
        }
        finally { Remove(temporary); }
        foreach (var old in List().Skip(Kept)) Remove(Path.Combine(folder, old.Id));
        foreach (var left in Directory.EnumerateDirectories(folder, Temporary + "*").Where(x => Directory.GetCreationTimeUtc(x) < now.AddDays(-1))) Remove(left);
        return $"Kept {kept.Title} as the last working version";
    }

    /// <summary>Forgets every kept version on this server.</summary>
    public void Clear() => Remove(folder);

    // The copies hold settings files, which can hold secrets.
    private static void Secure(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path); // Inherits the rights of Runner's data folder.
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void Write(string target, KeptVersion kept)
    {
        var temporary = Path.Combine(target, Info + "." + Guid.NewGuid().ToString("N"));
        File.WriteAllText(temporary, JsonSerializer.Serialize(kept)); File.Move(temporary, Path.Combine(target, Info), true);
    }

    private static void Remove(string path)
    { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } } // A run still uses it; the next time it is gone.

    private static long? Size(DirectoryInfo folder, CancellationToken ct)
    {
        long bytes = 0; var files = 0;
        foreach (var file in folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
        { ct.ThrowIfCancellationRequested(); if (++files > ApplicationCopy.MaxFiles || (bytes += file.Length) > MaxBytes) return null; }
        return bytes;
    }
}

/// <summary><c>run.previous</c>: the handler tells that a new version failed and its last working version did the work.</summary>
public sealed class ApplicationRuns(RunMeasures measures) : IHostOperation, IJobCompletionParticipant
{
    public const string OperationName = "run.previous", PreviousCode = "ran_previous_version";
    public string Name => OperationName;
    public sealed record Request(string? Detail);

    public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct)
    {
        Request? request;
        try { request = JsonSerializer.Deserialize<Request>(requestJson, JsonSerializerOptions.Web); } catch (JsonException) { throw new JobExecutionException("invalid_note"); }
        if (request?.Detail is not { Length: > 0 and <= 500 } detail || detail.Any(char.IsControl)) throw new JobExecutionException("invalid_note");
        measures.Note(call.Job, detail);
        return Task.FromResult("{}");
    }

    public bool HasWork(Job job) => measures.NoteOf(job) is not null;

    /// <summary>The run succeeded, so without this alert nobody would learn that the new version is broken.</summary>
    public Task OnCompletingAsync(RunnerDb db, Job job, JobState finalState, DateTime now, CancellationToken ct)
    {
        if (finalState == JobState.Succeeded && measures.NoteOf(job) is { } detail)
            db.Alerts.Add(new JobAlert { Id = Guid.NewGuid(), JobId = job.Id, ScheduleId = UsualRuns.ScheduleOf(job), JobType = job.Type, ErrorCode = PreviousCode, Detail = detail, CreatedUtc = now, NextDeliveryUtc = now });
        return Task.CompletedTask;
    }
}
