using System.Text.Json;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

/// <summary>Kept versions, the check of a result in the database and the comparison of a new version. The programs are small scripts.</summary>
public sealed class ApplicationVersionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("runner-versions-").FullName;
    private readonly List<string> logs = []; private readonly List<(string Name, string Request)> calls = [];
    private readonly OperationOptions options;
    private readonly ApplicationDefinition app;
    public ApplicationVersionTests()
    {
        options = new() { VersionsFolder = Path.Combine(root, "kept") }; Install("echo one"); File.WriteAllText(Path.Combine(root, "app", "settings.txt"), "first");
        options.Applications["app"] = app = new() { FileName = Path.Combine(root, "app", "report"), KeepVersions = KeepVersions.Button, Environment = new() { ["PATH"] = "/usr/bin:/bin" }, AllowedSettings = ["Report:Day"] };
    }
    public void Dispose() => Directory.Delete(root, true);

    private string Install(string script, string folder = "app")
    {
        Directory.CreateDirectory(Path.Combine(root, folder)); var path = Path.Combine(root, folder, "report"); var text = "#!/bin/sh\n" + script + "\n";
        if (OperatingSystem.IsWindows()) { File.WriteAllText(path, text); return path; }
        // Written by another process: a program that some other test starts meanwhile would inherit the open file, and Linux refuses to run a file that is open for writing.
        using var writer = System.Diagnostics.Process.Start("/bin/sh", ["-c", "printf %s \"$1\" > \"$2\" && chmod 700 \"$2\"", "sh", text, path]); writer.WaitForExit(); Assert.Equal(0, writer.ExitCode);
        return path;
    }
    private JobContext Context => new(Guid.NewGuid(), "{}", 1) { WriteLogAsync = (level, text, _) => { lock (logs) logs.Add(level + "|" + text); return Task.CompletedTask; }, InvokeHostAsync = (name, request, _) => { lock (calls) calls.Add((name, request)); return Task.FromResult("{}"); } };
    private ApplicationCommands Commands => new(Options.Create(options));
    private async Task<(string? Output, string? Code)> Run(string? version = null)
    { try { return ((await Commands.ExecuteAsync(new("app", Version: version), Context, default)).StandardOutput.Trim(), null); } catch (JobExecutionException e) { return (null, e.Code); } }
    private ApplicationVersions Versions => new(options, "app");

    [Fact] public async Task The_last_working_version_can_be_run_when_the_new_one_fails()
    {
        Install("echo one; cat \"$(dirname \"$0\")/settings.txt\""); Assert.Equal(("one\nfirst", null), await Run()); Assert.Single(Versions.List()); await Run(); Assert.Single(Versions.List());
        Assert.Equal("previous_version_not_kept", (await Run(ProcessRequest.Previous)).Code); // The installed one is no way back.
        Install("echo two; exit 4"); File.WriteAllText(Path.Combine(root, "app", "settings.txt"), "second"); Assert.Equal("process_exit_4", (await Run()).Code); Assert.Single(Versions.List());
        Assert.Equal(("one\nfirst", null), await Run(ProcessRequest.Previous)); Assert.DoesNotContain(calls, x => x.Name == ApplicationRuns.OperationName); // Somebody asked for it.
        for (var i = 3; i < 6; i++) { Install("echo " + i); Assert.Equal((i.ToString(System.Globalization.CultureInfo.InvariantCulture), null), await Run()); await Task.Delay(5); }
        Assert.Equal(ApplicationVersions.Kept, Versions.List().Count); Assert.Equal(("4", null), await Run(ProcessRequest.Previous)); Assert.Equal(2, Directory.GetDirectories(Path.Combine(root, "kept", "app")).Length);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(root, "kept", "app")));
        Versions.Clear(); Assert.Empty(Versions.List()); app.KeepVersions = null; await Run(); Assert.Empty(Versions.List());
    }

    [Fact] public async Task A_new_version_that_fails_is_replaced_at_once_when_this_is_chosen()
    {
        app.KeepVersions = KeepVersions.Automatic; await Run(); Install("echo two; exit 4"); Assert.Equal(("one", null), await Run());
        var note = Assert.Single(calls, x => x.Name == ApplicationRuns.OperationName).Request; Assert.Contains("process_exit_4", note); Assert.DoesNotContain(root, note); Assert.Contains(logs, x => x.StartsWith("Warning|The installed version is new", StringComparison.Ordinal));
        // The old version fails too: the cause lies elsewhere, and the new version's error is reported.
        Install("test -f \"$(dirname \"$0\")/../../../../gone\" && echo one || exit 5"); calls.Clear(); File.WriteAllText(Path.Combine(root, "gone"), ""); Install("test -f " + root + "/gone && echo three"); Assert.Equal(("three", null), await Run());
        File.Delete(Path.Combine(root, "gone")); Assert.Equal("process_exit_1", (await Run()).Code); // A version that worked before is not replaced.
        Install("test -f " + root + "/gone && echo four; exit 6"); Versions.Clear(); File.WriteAllText(Path.Combine(root, "gone"), ""); Assert.Equal("process_exit_6", (await Run()).Code); Assert.DoesNotContain(calls, x => x.Name == ApplicationRuns.OperationName);
    }

    [Fact] public async Task A_failed_start_and_a_missing_program_use_the_kept_version_and_a_time_limit_does_not()
    {
        app.KeepVersions = KeepVersions.Automatic; await Run(); File.WriteAllText(app.FileName, "not a program"); Assert.Equal(("one", null), await Run());
        File.Delete(app.FileName); Assert.Equal(("one", null), await Run());
        Install("sleep 30"); await Assert.ThrowsAsync<JobExecutionException>(() => Commands.ExecuteAsync(new("app", TimeoutSeconds: 1), Context, default)); Assert.DoesNotContain(logs, x => x.Contains("process_timeout. Trying", StringComparison.Ordinal));
    }

    [Fact] public async Task A_program_is_not_started_when_something_it_needs_is_missing()
    {
        var started = Path.Combine(root, "started"); Install("touch " + started + "; echo one"); app.KeepVersions = null;
        app.Before = new() { FreeGigabytes = 100000 }; Assert.Equal("start_disk_full", (await Run()).Code); Assert.Contains(logs, x => x.StartsWith("Error|The program was not started.", StringComparison.Ordinal) && x.Contains("GB free"));
        app.Before = new() { Folders = [Path.Combine(root, "exchange")] }; Assert.Equal("start_folder_missing", (await Run()).Code); Assert.DoesNotContain(logs, x => x.Contains(root)); Assert.False(File.Exists(started));
        // It comes back while Runner looks again.
        var run = Run(); await Task.Delay(1000); Directory.CreateDirectory(Path.Combine(root, "exchange")); Assert.Equal(("one", null), await run); Assert.True(File.Exists(started));
        app.Before = new() { FreeGigabytes = 1, Databases = ["gone"] }; Assert.Equal("start_database_unreachable", (await Run()).Code); Assert.DoesNotContain("Before", JsonSerializer.Serialize(new ApplicationDefinition()));
        var catalog = new ApplicationCatalog(null!, Options.Create(options));
        app.Before = new() { Folders = ["exchange"] }; Assert.NotNull(catalog.Problem("app", app)); app.Before = new() { FreeGigabytes = 0 }; Assert.NotNull(catalog.Problem("app", app));
    }

    [Fact] public async Task A_new_version_runs_with_the_values_of_the_real_run_and_its_own()
    {
        Assert.False(await Commands.IsValidAsync(new("app", TrialOf: Guid.NewGuid()), default)); Assert.False(await Commands.IsValidAsync(new("app", Version: "other"), default));
        await Assert.ThrowsAsync<JobExecutionException>(() => Commands.TryAsync(new("app"), Context, default));
        app.Trial = new() { FileName = Install("echo \"$Report__Day $Report__Output\"; exit 3", "new"), Settings = new() { ["Report:Output"] = "test" } };
        var (result, code) = await Commands.TryAsync(new("app", Settings: new() { ["Report:Day"] = JsonSerializer.SerializeToElement("monday") }), Context, default); Assert.Equal(("monday test", "process_exit_3"), (result!.StandardOutput.Trim(), code)); Assert.Empty(Versions.List());
        Assert.DoesNotContain("FileName", JsonSerializer.Serialize(new ProcessRequest("app"))); Assert.DoesNotContain("trialOf", JsonSerializer.Serialize(new ProcessRequest("app"), JsonSerializerOptions.Web)); Assert.DoesNotContain("version", JsonSerializer.Serialize(new ProcessRequest("app"), JsonSerializerOptions.Web));
    }

    [Fact] public void Only_real_differences_between_two_versions_are_shown()
    {
        ProcessResult Result(string output, double ms = 1000, double? sql = 5) => new(0, output, "", false, ms, sql is null ? [] : new() { [UsualRuns.SqlCommands] = sql.Value });
        Assert.Empty(ApplicationTrials.Compare(Result("2026-12-24T10:00:00Z took 15 ms\nrows 4\n"), Result("2026-12-24T10:00:09Z took 3 ms\r\nrows 4", 1900), null));
        Assert.Equal(["Output, line 2: \"rows 4\" → \"rows 5\"", "SQL commands: 5 → 2100", "Duration: 1 s → 9 s"], ApplicationTrials.Compare(Result("a\nrows 4"), Result("a\nrows 5", 9000, 2100), null).Select(x => x.Replace("2,100", "2100")));
        Assert.Empty(ApplicationTrials.Compare(Result("a", sql: null), Result("a"), null)); Assert.Equal(["The new version failed: process_timeout"], ApplicationTrials.Compare(Result("a"), null, "process_timeout"));
        Assert.Equal(6, ApplicationTrials.Compare(Result(string.Join('\n', Enumerable.Range(0, 50))), Result(string.Join('\n', Enumerable.Range(100, 50))), null).Length); Assert.Equal(["Output, line 2: nothing → \"b\""], ApplicationTrials.Compare(Result("a"), Result("a\nb"), null));
    }

    [Fact] public void Setup_checks_the_new_rules_and_leaves_unused_ones_out()
    {
        var catalog = new ApplicationCatalog(null!, Options.Create(new OperationOptions())); string? Problem(Action<ApplicationDefinition> change) { var x = JsonSerializer.Deserialize<ApplicationDefinition>(JsonSerializer.Serialize(app))!; change(x); return catalog.Problem("app", x); }
        if (OperatingSystem.IsWindows()) return;
        Assert.Null(Problem(x => { })); Assert.NotNull(Problem(x => x.KeepVersions = "Always")); Assert.Contains("check", Problem(x => x.Check = new() { Connection = "main" })); Assert.Null(Problem(x => x.Check = new() { Connection = "main", CommandText = "SELECT 1" }));
        Assert.Contains("another folder", Problem(x => x.Trial = new() { FileName = x.FileName })); Assert.Contains("New version", Problem(x => x.Trial = new() { FileName = "/missing" })); Assert.Contains("shells", Problem(x => x.Trial = new() { FileName = "/bin/sh" })); Assert.Null(Problem(x => x.Trial = new() { FileName = Install("true", "new") }));
        var plain = JsonSerializer.Serialize(new ApplicationDefinition()); foreach (var name in new[] { "Check", "KeepVersions", "Trial" }) Assert.DoesNotContain(name, plain);
    }

    [DatabaseFact("TEST_DATABASE_POSTGRES")] public Task PostgreSQL_confirms_a_result() => Confirms("Postgres", "TEST_DATABASE_POSTGRES");
    [DatabaseFact("TEST_DATABASE_MSSQL")] public Task MSSQL_confirms_a_result() => Confirms("Mssql", "TEST_DATABASE_MSSQL");
    private async Task Confirms(string provider, string variable)
    {
        options.Connections["main"] = new() { Provider = provider, ConnectionString = Environment.GetEnvironmentVariable(variable)! };
        async Task<string?> Check(string sql) { app.Check = new() { Connection = "main", CommandText = sql }; try { await Commands.ExecuteAsync(new("app", Settings: new() { ["Report:Day"] = JsonSerializer.SerializeToElement("monday") }), Context, default); return null; } catch (JobExecutionException e) { return e.Code; } }
        foreach (var good in new[] { "SELECT 3", "SELECT 'yes'", "SELECT @started", "SELECT 1 WHERE @Report_Day = 'monday'", "SELECT 1 WHERE @started > '2020-01-01'" }) Assert.Null(await Check(good));
        foreach (var bad in new[] { "SELECT 0", "SELECT ''", "SELECT NULL", "SELECT 1 WHERE 1 = 0", "SELECT 0.0", "SELECT 1 WHERE @Report_Day = 'sunday'" }) Assert.Equal("result_check_failed", await Check(bad));
        Assert.Contains(logs, x => x.StartsWith("Error|The check of the result", StringComparison.Ordinal)); Assert.Equal("result_check_not_possible", await Check("SELECT missing FROM nowhere"));
        Install("exit 3"); Assert.Equal("process_exit_3", await Check("SELECT 0")); // The program's own answer comes first.
    }
}
