using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Runner.Engine;

/// <summary>An application set up in the dashboard. Every node reads it from the database; the program must exist on each of them.</summary>
public sealed class ApplicationRecord
{
    public string Name { get; set; } = "";
    public string DefinitionJson { get; set; } = "{}";
    public int Revision { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public enum ApplicationChange { Done, NotFound, Conflict, InUse, Configured, Full }

/// <summary>Applications from configuration together with those set up in the dashboard. Configuration wins for the same name.</summary>
public sealed partial class ApplicationCatalog(IDbContextFactory<RunnerDb> factory, IOptions<OperationOptions> options)
{
    /// <summary>All definitions are sent to an isolated child in one message, so their number and size are limited.</summary>
    public const int MaxApplications = 100, MaxDefinitionLength = 4000;
    private static readonly string[] Shells = ["cmd", "command", "powershell", "pwsh", "wscript", "cscript", "mshta", "sh", "bash", "dash", "zsh", "ksh", "fish", "csh", "tcsh", "busybox"];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")] private static partial Regex ApplicationName();
    [GeneratedRegex("^(secret|connection)/[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")] private static partial Regex SecretReference();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.()-]{0,199}$")] private static partial Regex VariableName();

    public async Task<ApplicationDefinition?> FindAsync(string name, CancellationToken ct)
    {
        if (options.Value.Applications.TryGetValue(name, out var configured)) return configured;
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Applications.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, ct) is { } record ? Read(record) : null;
    }

    public async Task<OperationOptions> LoadAsync(CancellationToken ct)
    {
        var all = new Dictionary<string, ApplicationDefinition>(options.Value.Applications, StringComparer.Ordinal);
        foreach (var record in await ListAsync(ct)) if (Read(record) is { } definition) all.TryAdd(record.Name, definition);
        return new() { Connections = options.Value.Connections, Secrets = options.Value.Secrets, Applications = all, ApplicationFolders = options.Value.ApplicationFolders };
    }

    public async Task<List<ApplicationRecord>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Applications.AsNoTracking().OrderBy(x => x.Name).Take(MaxApplications).ToListAsync(ct);
    }

    // The folder restriction also applies to definitions that were saved before it was configured.
    private ApplicationDefinition? Read(ApplicationRecord record) =>
        JsonSerializer.Deserialize<ApplicationDefinition>(record.DefinitionJson, JsonSerializerOptions.Web) is { } definition && Permitted(definition.FileName) ? definition : null;

    public bool Permitted(string path) => OperationOptions.Inside(options.Value.ApplicationFolders, path);

    /// <summary>What is wrong with a definition entered in the dashboard, or null.</summary>
    public string? Problem(string name, ApplicationDefinition x)
    {
        if (!ApplicationName().IsMatch(name)) return "Use letters, digits, '.', '-' and '_' in the name (at most 64)";
        if (x.FileName is null || x.WorkingDirectory is null || x.SettingsFile is null || x.Arguments is null || x.AllowedSettings is null || x.Environment is null || x.SecretSettings is null) return "The definition is incomplete";
        if (!Path.IsPathFullyQualified(x.FileName) || x.FileName.Contains('\0') || !File.Exists(x.FileName)) return "The program was not found on this server, or Runner's account may not read it";
        if (!Permitted(x.FileName)) return "Programs in this folder are not allowed (Operations:ApplicationFolders)";
        // Batch files are run by cmd.exe, which interprets their arguments.
        if (OperatingSystem.IsWindows() && !x.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "Choose an .exe file";
        if (Shells.Contains(Path.GetFileNameWithoutExtension(x.FileName), StringComparer.OrdinalIgnoreCase)) return "Command shells cannot be set up as an application";
        if (x.WorkingDirectory.Length > 0 && (!Path.IsPathFullyQualified(x.WorkingDirectory) || !Directory.Exists(x.WorkingDirectory))) return "The working folder was not found on this server";
        if (x.Arguments.Length > 32 || x.Arguments.Any(a => a is null || a.Contains('\0'))) return "At most 32 fixed arguments are allowed";
        if (x.AllowedSettings.Length > 64 || x.AllowedSettings.Any(s => s is null || s.Length > 200 || !ApplicationCommands.SettingName().IsMatch(s.EndsWith(":*", StringComparison.Ordinal) ? s[..^2] : s)))
            return "A parameter name is not valid, or there are more than 64";
        if (x.SecretSettings.Count > 32 || x.SecretSettings.Any(s => s.Key.Length > 200 || !ApplicationCommands.SettingName().IsMatch(s.Key) || s.Value is null || !SecretReference().IsMatch(s.Value)))
            return "A secret setting is not valid, or there are more than 32";
        if (x.Environment.Any(e => !VariableName().IsMatch(e.Key) || e.Value is null || e.Value.Contains('\0'))) return "An environment variable is not valid";
        var folder = x.WorkingDirectory.Length > 0 ? x.WorkingDirectory : Path.GetDirectoryName(x.FileName)!;
        if (x.SettingsFile.Length > 0 && (Path.IsPathRooted(x.SettingsFile) || x.SettingsFile.Split('/', '\\').Contains("..") || !File.Exists(Path.Combine(folder, x.SettingsFile)))) return "The settings file was not found in the application's folder";
        if (x.FailOnOutput?.Length > 20 || x.FailOnOutput?.Any(t => t is null || t.Length is 0 or > 200 || t.Any(char.IsControl)) == true) return "At most 20 texts with 200 characters each can mark a run as failed";
        if (x.RequiredFiles?.Length > 10 || x.RequiredFiles?.Any(f => f is null || f.Length is 0 or > 400 || f.Any(char.IsControl)) == true) return "At most 10 expected files are possible";
        foreach (var file in x.RequiredFiles ?? [])
        {
            var parts = file.Split('/', '\\'); if (parts.Contains("..")) return "An expected file cannot be written with \"..\"";
            if (parts[..^1].Any(p => p.AsSpan().ContainsAny('*', '?'))) return "In an expected file, * and ? work in the name only, not in the folder";
            if (file.Contains('{')) return "Write * for the part of an expected file that changes; only files written by the run itself count";
            // The copy is removed after the run, and the file with it.
            if (x.SettingsFile.Length > 0 && !Path.IsPathFullyQualified(file)) return "Write the full path of the expected file: this application runs in a temporary copy of its folder";
        }
        return JsonSerializer.Serialize(x, JsonSerializerOptions.Web).Length > MaxDefinitionLength ? "The definition is too long" : null;
    }

    /// <param name="revision">Zero creates the application; otherwise the revision that was edited.</param>
    public async Task<ApplicationChange> SaveAsync(string name, ApplicationDefinition definition, int revision, DateTime now, CancellationToken ct)
    {
        if (options.Value.Applications.ContainsKey(name)) return ApplicationChange.Configured;
        var json = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web);
        await using var db = await factory.CreateDbContextAsync(ct);
        if (revision != 0)
            return await db.Applications.Where(x => x.Name == name && x.Revision == revision).ExecuteUpdateAsync(s => s.SetProperty(x => x.DefinitionJson, json)
                .SetProperty(x => x.UpdatedUtc, now).SetProperty(x => x.Revision, x => x.Revision + 1), ct) == 1 ? ApplicationChange.Done : ApplicationChange.Conflict;
        if (await db.Applications.CountAsync(ct) >= MaxApplications) return ApplicationChange.Full;
        db.Applications.Add(new ApplicationRecord { Name = name, DefinitionJson = json, Revision = 1, UpdatedUtc = now });
        try { await db.SaveChangesAsync(ct); return ApplicationChange.Done; }
        catch (DbUpdateException) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            if (await db.Applications.AnyAsync(x => x.Name == name, ct)) return ApplicationChange.Conflict;
            throw;
        }
    }

    /// <summary>Removes an application unless a schedule still runs it.</summary>
    public async Task<ApplicationChange> DeleteAsync(string name, string processType, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        foreach (var payload in await db.Schedules.AsNoTracking().Where(x => x.Type == processType).Select(x => x.Payload).ToListAsync(ct))
            if (JsonSerializer.Deserialize<ProcessRequest>(payload, JsonSerializerOptions.Web)?.Application == name) return ApplicationChange.InUse;
        return await db.Applications.Where(x => x.Name == name).ExecuteDeleteAsync(ct) == 1 ? ApplicationChange.Done : ApplicationChange.NotFound;
    }
}
