using System.Globalization;
using Runner.Contracts;
namespace Runner.Engine;

/// <summary>Conditions for starting a program, so that it does not stop halfway because of them.</summary>
public sealed class StartCheck
{
    /// <summary>Free space on the disks of the program, its working folder and <see cref="Folders"/>.</summary>
    public int? FreeGigabytes { get; set; }
    /// <summary>Folders that must exist and be readable.</summary>
    public string[] Folders { get; set; } = [];
    /// <summary>Named database connections that must answer.</summary>
    public string[] Databases { get; set; } = [];
}

internal sealed class StartChecks(DatabaseCommands database)
{
    private const int Tries = 3;
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5), Limit = TimeSpan.FromSeconds(15);

    /// <summary>Returns when everything is in order. A folder or database that is away for a moment is asked again; nothing has been started, so that does no harm.</summary>
    public async Task RunAsync(ApplicationDefinition definition, StartCheck check, JobContext context, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await ProblemAsync(definition, check, ct) is not { } problem) return;
            if (attempt < Tries && problem.Code != "start_disk_full") { await Task.Delay(Pause, ct); continue; }
            if (context.WriteLogAsync is { } write) await write("Error", $"The program was not started. {problem.Text}", ct);
            throw new JobExecutionException(problem.Code);
        }
    }

    private async Task<(string Code, string Text)?> ProblemAsync(ApplicationDefinition definition, StartCheck check, CancellationToken ct)
    {
        foreach (var folder in check.Folders)
        {
            // A share that hangs must not hold the job; the look itself cannot be cancelled.
            var look = Task.Run(() => { try { _ = new DirectoryInfo(folder).EnumerateFileSystemInfos().Any(); return Directory.Exists(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }, CancellationToken.None);
            try { if (!await look.WaitAsync(Limit, ct)) return ("start_folder_missing", $"The folder {Short(folder)} does not exist, or Runner's account may not read it"); }
            catch (TimeoutException) { return ("start_folder_missing", $"The folder {Short(folder)} did not answer within {Limit.TotalSeconds} seconds"); }
        }
        if (check.FreeGigabytes is { } needed)
            foreach (var path in new[] { Path.GetDirectoryName(ProgramFacts.ProgramOf(definition))!, definition.WorkingDirectory }.Concat(check.Folders).Where(x => x.Length > 0))
                if (Free(path) is { } free && free < needed) return ("start_disk_full", $"The disk of the folder {Short(path)} has {free.ToString("0.#", CultureInfo.InvariantCulture)} GB free, but {needed} GB are needed");
        foreach (var name in check.Databases)
            try { await database.RunAsync(new DatabaseRequest(name, "SELECT 1", Mode: "scalar", TimeoutSeconds: (int)Limit.TotalSeconds), ct); }
            catch (JobExecutionException e) { return ("start_database_unreachable", $"The database {name} did not answer: {e.Code}"); }
        return null;
    }

    /// <summary>Full paths are for administrators only, the job log is not.</summary>
    private static string Short(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? '"' + name + '"' : "at the top of the drive";

    /// <returns>Null when it cannot be told, for example for a network path on Windows.</returns>
    private static double? Free(string path)
    { try { return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : path).AvailableFreeSpace / 1073741824d; } catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; } }
}
