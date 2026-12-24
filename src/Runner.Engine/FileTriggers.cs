using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
namespace Runner.Engine;

/// <summary>Starts a schedule for every file that arrives in a folder.</summary>
public sealed class FileTrigger
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ScheduleId { get; set; }
    public string Folder { get; set; } = "";
    /// <summary>Names to look for, for example <c>*.csv;*.txt</c>.</summary>
    public string Pattern { get; set; } = "*";
    /// <summary>A file is complete when it has not changed for this long and nobody writes to it.</summary>
    public int SettleSeconds { get; set; } = 10;
    /// <summary>Also start for files that are there when the trigger is switched on.</summary>
    public bool IncludeExisting { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>False until the first look at the folder, which notes the files that are already there.</summary>
    public bool Ready { get; set; }
    public int Revision { get; set; }
    public DateTime? LastFileUtc { get; set; }
    /// <summary>Why the folder could not be read the last time.</summary>
    public string? Problem { get; set; }
}

/// <summary>A file seen in a watched folder. One version of a file, told by its size and time, starts one run.</summary>
public sealed class FileArrival
{
    public const int MaxName = 255;
    public Guid TriggerId { get; set; }
    public string Name { get; set; } = "";
    public long Length { get; set; }
    public DateTime WrittenUtc { get; set; }
    public DateTime ChangedUtc { get; set; }
    public bool Handled { get; set; }
    /// <summary>Since when it is no longer in the folder. The row stays for a while: a share that was away must not start everything again.</summary>
    public DateTime? GoneUtc { get; set; }
}

public sealed record FileTriggerDefinition(Guid ScheduleId, string Folder, string Pattern = "*", int SettleSeconds = 10, bool IncludeExisting = false, bool Enabled = true);

/// <summary>Set-up of folder triggers, and the look into the folders by the scheduling node.</summary>
public sealed class FileTriggerService(IDbContextFactory<RunnerDb> factory, IOptions<OperationOptions> options, ILogger<FileTriggerService> log)
{
    public const int MaxTriggers = 100, MaxFiles = 10000;
    // Names that programs use while they copy or download.
    private static readonly string[] Partial = [".tmp", ".part", ".partial", ".filepart", ".crdownload"];
    private readonly Dictionary<Guid, Task> running = [];
    // Only saves database reads while a folder does not change; every decision is made in the database.
    private readonly ConcurrentDictionary<Guid, (int Revision, string Files)> settled = new();

    /// <summary>A server that limits the folders of programs shows no others until they are allowed too.</summary>
    public bool Permitted(string folder) => OperationOptions.Inside(options.Value.FileFolders.Length > 0 ? options.Value.FileFolders : options.Value.ApplicationFolders, folder);
    public string[] Roots => options.Value.FileFolders.Length > 0 ? options.Value.FileFolders : options.Value.ApplicationFolders;

    // ---- Set-up ----------------------------------------------------------------------------------------------------

    public async Task<List<FileTrigger>> ListAsync(CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); return await db.FileTriggers.AsNoTracking().OrderBy(x => x.Id).Take(MaxTriggers).ToListAsync(ct); }

    /// <exception cref="ArgumentException">The input is not valid; the message is for the operator.</exception>
    public async Task<ConnectionChange> SaveAsync(Guid id, FileTriggerDefinition x, int revision, CancellationToken ct)
    {
        static void Need(bool valid, string message) { if (!valid) throw new ArgumentException(message); }
        Need(x.Folder is { Length: > 0 and <= 1000 } && !x.Folder.Contains('\0') && Path.IsPathFullyQualified(x.Folder), "Choose the folder with its full path");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(x.Folder));
        Need(Permitted(folder), "This folder is not allowed on this server (Operations:FileFolders)");
        Need(x.Pattern is { Length: > 0 and <= 200 } && Patterns(x.Pattern).Length > 0 && !x.Pattern.Any(c => c is '/' or '\\' || char.IsControl(c)), "Write the file names like *.csv, without a folder");
        Need(x.SettleSeconds is >= 1 and <= 3600, "The waiting time must be between 1 and 3600 seconds");
        try { Need(Directory.Exists(folder), "The folder was not found on this server, or Runner's account may not read it"); _ = new DirectoryInfo(folder).EnumerateFiles().Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ArgumentException("Runner's account may not read this folder"); }
        await using var db = await factory.CreateDbContextAsync(ct);
        Need(await db.Schedules.AnyAsync(s => s.Id == x.ScheduleId, ct), "Choose the schedule to start");
        var current = await db.FileTriggers.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);
        if (current is null ? revision != 0 : current.Revision != revision) return ConnectionChange.Conflict;
        if (current is null)
        {
            if (await db.FileTriggers.CountAsync(ct) >= MaxTriggers) return ConnectionChange.Full;
            db.FileTriggers.Add(new FileTrigger { Id = id, ScheduleId = x.ScheduleId, Folder = folder, Pattern = x.Pattern, SettleSeconds = x.SettleSeconds, IncludeExisting = x.IncludeExisting, Enabled = x.Enabled, Revision = 1 });
            await db.SaveChangesAsync(ct); return ConnectionChange.Done;
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Another folder, other names or a new start: look at what is there first, as for a new trigger.
        var ready = current.Ready && current.Folder == folder && current.Pattern == x.Pattern && (current.Enabled || !x.Enabled);
        if (await db.FileTriggers.Where(t => t.Id == id && t.Revision == revision).ExecuteUpdateAsync(s => s.SetProperty(t => t.ScheduleId, x.ScheduleId).SetProperty(t => t.Folder, folder).SetProperty(t => t.Pattern, x.Pattern)
            .SetProperty(t => t.SettleSeconds, x.SettleSeconds).SetProperty(t => t.IncludeExisting, x.IncludeExisting).SetProperty(t => t.Enabled, x.Enabled).SetProperty(t => t.Ready, ready)
            .SetProperty(t => t.Problem, (string?)null).SetProperty(t => t.Revision, t => t.Revision + 1), ct) == 0) return ConnectionChange.Conflict;
        if (current.Folder != folder) await db.FileArrivals.Where(a => a.TriggerId == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return ConnectionChange.Done;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct); await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.FileTriggers.Where(x => x.Id == id).ExecuteDeleteAsync(ct) == 0) return false;
        await db.FileArrivals.Where(x => x.TriggerId == id).ExecuteDeleteAsync(ct); await tx.CommitAsync(ct); return true;
    }

    private static string[] Patterns(string text) => text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // ---- Looking into the folders ----------------------------------------------------------------------------------

    /// <summary>
    /// Starts a look into every folder and returns without waiting for it: a network folder that does not answer must neither
    /// delay the schedules nor the other folders. Called by the scheduling node only.
    /// </summary>
    public async Task BeatAsync(DateTime now, CancellationToken ct)
    {
        List<FileTrigger> triggers;
        await using (var db = await factory.CreateDbContextAsync(ct)) triggers = await db.FileTriggers.AsNoTracking().Where(x => x.Enabled).OrderBy(x => x.Id).Take(MaxTriggers).ToListAsync(ct);
        foreach (var gone in running.Where(x => x.Value.IsCompleted).Select(x => x.Key).ToList()) running.Remove(gone);
        foreach (var trigger in triggers.Where(x => !running.ContainsKey(x.Id)))
            running[trigger.Id] = Task.Run(async () =>
            {
                try { await ScanAsync(trigger, now, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception e) { log.LogWarning("Looking for files of trigger {TriggerId} failed: {ErrorType}", trigger.Id, e.GetType().Name); }
            }, CancellationToken.None);
    }

    /// <summary>One look into one folder. Every change of a file's state is conditional, so two nodes never start the same file twice.</summary>
    /// <returns>How many files start a run.</returns>
    public async Task<int> ScanAsync(FileTrigger trigger, DateTime now, CancellationToken ct)
    {
        string? problem = null; var found = new List<(string Name, long Length, DateTime Written)>();
        try
        {
            if (!Permitted(trigger.Folder)) problem = "This folder is not allowed on this server (Operations:FileFolders)";
            else found = List(trigger);
            if (found.Count > MaxFiles) { problem = $"The folder holds more than {MaxFiles} matching files. Move old ones away"; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { problem = $"{Environment.MachineName} cannot read the folder"; }
        await using var db = await factory.CreateDbContextAsync(ct);
        if (problem is not null) { settled.TryRemove(trigger.Id, out _); await SayAsync(db, trigger, problem, ct); return 0; }
        var files = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', found.Select(x => $"{x.Name}/{x.Length}/{x.Written.Ticks}")))));
        if (settled.TryGetValue(trigger.Id, out var before) && before == (trigger.Revision, files)) return 0;

        var rows = await db.FileArrivals.AsNoTracking().Where(x => x.TriggerId == trigger.Id).ToDictionaryAsync(x => x.Name, ct);
        var baseline = !trigger.Ready && !trigger.IncludeExisting; var complete = new List<FileArrival>(); var open = false;
        foreach (var (name, length, written) in found)
        {
            if (!rows.Remove(name, out var row))
            { db.FileArrivals.Add(new FileArrival { TriggerId = trigger.Id, Name = name, Length = length, WrittenUtc = written, ChangedUtc = now, Handled = baseline }); open |= !baseline; continue; }
            var same = row.Length == length && row.WrittenUtc == written;
            if (!same || row.GoneUtc is not null || (baseline && !row.Handled))
            {
                await db.FileArrivals.Where(x => x.TriggerId == trigger.Id && x.Name == name && x.Length == row.Length && x.WrittenUtc == row.WrittenUtc && x.Handled == row.Handled)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Length, length).SetProperty(x => x.WrittenUtc, written).SetProperty(x => x.GoneUtc, (DateTime?)null)
                        .SetProperty(x => x.Handled, baseline || (same && row.Handled)).SetProperty(x => x.ChangedUtc, same ? row.ChangedUtc : now), ct);
                open |= !baseline && !(same && row.Handled);
            }
            else if (!row.Handled) { open = true; if (now >= row.ChangedUtc.AddSeconds(trigger.SettleSeconds)) complete.Add(row); }
        }
        await db.SaveChangesAsync(ct);
        var missing = rows.Values.Where(x => x.GoneUtc is null).Select(x => x.Name).ToArray();
        foreach (var names in missing.Chunk(500)) await db.FileArrivals.Where(x => x.TriggerId == trigger.Id && names.Contains(x.Name)).ExecuteUpdateAsync(s => s.SetProperty(x => x.GoneUtc, now), ct);
        if (!trigger.Ready) await db.FileTriggers.Where(x => x.Id == trigger.Id && x.Revision == trigger.Revision).ExecuteUpdateAsync(s => s.SetProperty(x => x.Ready, true), ct);

        var started = 0; string? unreadable = null;
        // Microseconds keep runs that begin together apart; milliseconds keep them in the order of their files.
        var due = RunTime(now);
        foreach (var file in complete)
        {
            var path = Path.Combine(trigger.Folder, file.Name);
            if (await Task.Run(() => Closed(path, file.Length), ct) is { } closed) { if (closed && await StartAsync(db, trigger, file, path, due.AddMilliseconds(started), now, ct)) started++; }
            else unreadable = $"Runner's account may not read {file.Name}";
        }
        await SayAsync(db, trigger, unreadable, ct);
        if (open || !trigger.Ready) settled.TryRemove(trigger.Id, out _); else settled[trigger.Id] = (trigger.Revision, files);
        return started;
    }

    internal static DateTime RunTime(DateTime now) => now.AddTicks(Random.Shared.Next(1000) * TimeSpan.TicksPerMicrosecond);

    private async Task<bool> StartAsync(RunnerDb db, FileTrigger trigger, FileArrival file, string path, DateTime due, DateTime now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.FileTriggers.Where(x => x.Id == trigger.Id && x.Enabled && x.Revision == trigger.Revision).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastFileUtc, now), ct) == 0 ||
            await db.FileArrivals.Where(x => x.TriggerId == trigger.Id && x.Name == file.Name && !x.Handled && x.Length == file.Length && x.WrittenUtc == file.WrittenUtc).ExecuteUpdateAsync(s => s.SetProperty(x => x.Handled, true), ct) == 0 ||
            await db.Schedules.Where(x => x.Id == trigger.ScheduleId).Select(x => x.TimeZoneId).SingleOrDefaultAsync(ct) is not { } zone) return false;
        var run = db.ScheduleRuns.Add(new ScheduleRun { ScheduleId = trigger.ScheduleId, DueUtc = due, Manual = true, Waiting = true, Cause = RunCauses.File, InputFile = path,
            Day = CalendarSchedule.LocalDate(now, TimeZoneInfo.FindSystemTimeZoneById(zone)) });
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true; }
        finally { run.State = EntityState.Detached; }
    }

    private static async Task SayAsync(RunnerDb db, FileTrigger trigger, string? problem, CancellationToken ct)
    { if (trigger.Problem != problem) await db.FileTriggers.Where(x => x.Id == trigger.Id && x.Revision == trigger.Revision).ExecuteUpdateAsync(s => s.SetProperty(x => x.Problem, problem), ct); }

    private static List<(string Name, long Length, DateTime Written)> List(FileTrigger trigger)
    {
        var patterns = Patterns(trigger.Pattern);
        return [.. new DirectoryInfo(trigger.Folder).EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
            .Where(x => x.Name.Length <= FileArrival.MaxName && patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, x.Name, ignoreCase: true) &&
                (!Partial.Contains(x.Extension.ToLowerInvariant()) || p.EndsWith(x.Extension, StringComparison.OrdinalIgnoreCase))))
            // Whole microseconds, as every database keeps them.
            .Take(MaxFiles + 1).Where(x => x.Exists).Select(x => (x.Name, x.Length, new DateTime(x.LastWriteTimeUtc.Ticks / 10 * 10, DateTimeKind.Utc))).OrderBy(x => x.Item3).ThenBy(x => x.Name, StringComparer.Ordinal)];
    }

    /// <summary>Whether nobody writes to the file any more; null when Runner may not read it at all.</summary>
    private static bool? Closed(string path, long length)
    {
        try { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1); return stream.Length == length; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return false; }
    }
}
