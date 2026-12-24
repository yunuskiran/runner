using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

/// <summary>Runs an ordinary .NET application (tests/Runner.TestApp), which has no knowledge of Runner.</summary>
public sealed class ApplicationTests
{
    private static readonly string Configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
    private static readonly string AppFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Runner.TestApp/bin", Configuration, "net11.0"));
    private readonly ConcurrentQueue<(string Level, string Message)> logs = new();
    private string Log => string.Join('\n', logs.Select(x => x.Level + "|" + x.Message));

    private static ApplicationCommands Apps(Action<ApplicationDefinition>? configure = null, string file = "Runner.TestApp")
    {
        var definition = new ApplicationDefinition { FileName = Path.Combine(AppFolder, file), AllowAdditionalArguments = true, AllowedSettings = ["Report:*"], Attach = true };
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } root) definition.Environment["DOTNET_ROOT"] = root;
        configure?.Invoke(definition);
        return new(Options.Create(new OperationOptions { Applications = new() { ["app"] = definition } }));
    }
    private static Dictionary<string, JsonElement> Set(params (string, object)[] values) => values.ToDictionary(x => x.Item1, x => JsonSerializer.SerializeToElement(x.Item2));
    private static bool Valid(ApplicationCommands apps, ProcessRequest request) => apps.IsValidAsync(request, default).GetAwaiter().GetResult();
    private Task<ProcessResult> Run(ApplicationCommands apps, string mode, Dictionary<string, JsonElement>? settings = null, int timeout = 60, params string[] more) =>
        apps.ExecuteAsync(new("app", [mode, .. more], timeout, settings), new JobContext(Guid.NewGuid(), "{}", 1)
        { WriteLogAsync = (level, message, _) => { logs.Enqueue((level, message)); return Task.CompletedTask; },
            InvokeHostAsync = (operation, request, _) => { Assert.Equal("run.measure", operation); reported = JsonDocument.Parse(request).RootElement; return Task.FromResult("{}"); } }, default);
    private JsonElement reported;

    [Fact] public async Task Statistics_of_the_application_are_reported_without_a_trace()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var database = Environment.GetEnvironmentVariable("TEST_DATABASE_MSSQL") ?? Environment.GetEnvironmentVariable("TEST_MSSQL");
        await Run(Apps(), "trace", null, 60, database is null ? [$"http://127.0.0.1:{port}/"] : [$"http://127.0.0.1:{port}/", database]);
        var measures = reported.GetProperty("measures");
        Assert.Equal(1, measures.GetProperty("httpRequests").GetDouble()); Assert.Equal(database is null ? 0 : 2, measures.GetProperty("sqlCommands").GetDouble());
        Assert.DoesNotContain("secret", reported.ToString());
        await Run(Apps(), "plain"); measures = reported.GetProperty("measures");
        Assert.Equal((2, 1, 0), (measures.GetProperty("logLines").GetDouble(), measures.GetProperty("warnings").GetDouble(), measures.GetProperty("sqlCommands").GetDouble()));
        Assert.Equal("file is missing", Assert.Single(reported.GetProperty("warnings").EnumerateArray()).GetString());
        await Run(Apps(x => x.Attach = false), "plain"); Assert.False(reported.GetProperty("measures").TryGetProperty("sqlCommands", out _)); // unknown is not zero
    }

    [Fact] public async Task Rules_of_an_application_turn_a_run_without_an_error_code_into_a_failure()
    {
        async Task<string?> Code(Action<ApplicationDefinition> rule, string mode = "plain", params string[] more) { logs.Clear(); try { await Run(Apps(rule), mode, null, 60, more); return null; } catch (JobExecutionException e) { return e.Code; } }
        foreach (var attach in new[] { true, false }) Assert.Equal("output_shows_failure", await Code(x => { x.Attach = attach; x.FailOnOutput = ["never", "is missing"]; }));
        Assert.Contains(logs, x => x.Level == "Error" && x.Message.Contains("\"is missing\"") && x.Message.Contains("file is missing"));
        Assert.Null(await Code(x => x.FailOnOutput = ["FILE IS MISSING"])); // Upper and lower case count.
        Assert.Equal("process_exit_3", await Code(x => x.FailOnOutput = ["very last"], "chatty")); // The program's own answer comes first.

        var folder = Directory.CreateTempSubdirectory("runner-rules-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "report-old.txt"), "old");
            Assert.Equal("expected_file_missing", await Code(x => x.RequiredFiles = [Path.Combine(folder, "report-*.txt")])); Assert.Contains("report-*.txt", Log); // The one of yesterday does not count.
            Assert.Null(await Code(x => { x.WorkingDirectory = folder; x.RequiredFiles = ["report-*.txt"]; }, "factory", Path.Combine(folder, "report-new.txt")));
            Assert.Equal("expected_file_missing", await Code(x => x.RequiredFiles = [Path.Combine(folder, "no-such-folder", "x.txt")]));
        }
        finally { Directory.Delete(folder, true); }

        var catalog = new ApplicationCatalog(null!, Options.Create(new OperationOptions())); var valid = new ApplicationDefinition { FileName = Path.Combine(AppFolder, "Runner.TestApp") };
        string? Problem(Action<ApplicationDefinition> change) { var x = JsonSerializer.Deserialize<ApplicationDefinition>(JsonSerializer.Serialize(valid))!; change(x); return catalog.Problem("app", x); }
        Assert.Null(Problem(x => { x.FailOnOutput = ["ERROR"]; x.RequiredFiles = ["out/*.csv"]; })); Assert.Contains("texts", Problem(x => x.FailOnOutput = [""]));
        foreach (var file in new[] { "../x", "*/x.txt", "{date:today}.txt" }) Assert.NotNull(Problem(x => x.RequiredFiles = [file])); Assert.Contains("full path", Problem(x => { x.SettingsFile = "appsettings.json"; x.RequiredFiles = ["x.txt"]; }));
        Assert.DoesNotContain("FailOnOutput", JsonSerializer.Serialize(valid)); // The fingerprint of applications without rules stays the same.
    }

    [Fact] public async Task Attached_application_gets_settings_and_its_ilogger_messages_reach_the_job()
    {
        await Run(Apps(), "host", Set(("Report:Day", "2026-12-22")));
        Assert.Contains("early=2026-12-22 day=2026-12-22", Log); // also before the host is built
        Assert.Contains("Information Program: ", Log);
        Assert.DoesNotContain("hidden by the application", Log);
        Assert.Contains(logs, x => x.Level == "Error" && x.Message.Contains("InvalidOperationException: boom"));
        Assert.Contains("plain line", Log);
        Assert.Equal(1, Log.Split("early=").Length - 1); // the console copy is not recorded a second time
    }
    [Fact] public async Task Application_without_a_logger_of_its_own_uses_runner()
    {
        await Run(Apps(), "bare"); Assert.Contains("Information Program: written without any logging setup", Log);
        logs.Clear(); await Run(Apps(x => x.Attach = false), "plain");
        Assert.Contains(logs, x => x.Level == "Information" && x.Message.Contains("started")); Assert.Contains(logs, x => x.Level == "Warning" && x.Message.Contains("file is missing"));
    }
    [Fact] public async Task Application_with_its_own_logger_factory_writes_to_both_places()
    {
        var file = Path.GetTempFileName();
        try
        {
            await Run(Apps(), "factory", null, 60, file);
            Assert.Contains("Warning Program: through the own factory", Log); Assert.Contains(logs, x => x.Level == "Error" && x.Message.Contains("InvalidOperationException: boom"));
            Assert.DoesNotContain("below the own level", Log); Assert.DoesNotContain("[own]", Log); Assert.Contains("plain line", Log);
            Assert.Equal("through the own factory\nfailed\nclosed\n", await File.ReadAllTextAsync(file));
            logs.Clear(); await Run(Apps(x => x.Attach = false), "factory", null, 60, file);
            Assert.Contains("[own] through the own factory", Log);
        }
        finally { File.Delete(file); }
    }
    [Fact] public async Task Attached_settings_win_when_the_host_reads_no_environment_variables()
    {
        await Run(Apps(), "strict", Set(("Report:Day", "hooked")));
        Assert.Contains("day=hooked", Log); Assert.Contains(logs, x => x.Level == "Warning");
        logs.Clear();
        await Run(Apps(x => x.Attach = false), "strict", Set(("Report:Day", "hooked")));
        Assert.Contains("day=from-file", Log);
    }
    [Fact] public async Task Settings_file_is_edited_in_a_temporary_copy()
    {
        var original = await File.ReadAllTextAsync(Path.Combine(AppFolder, "appsettings.json"));
        await Run(Apps(x => { x.Attach = false; x.SettingsFile = "appsettings.json"; }), "raw", Set(("Report:Day", "copied")));
        Assert.Contains("day=copied", Log);
        var folder = Log.Split("folder=")[1].Split('\n')[0];
        Assert.NotEqual(AppFolder + "/", folder); Assert.False(Directory.Exists(folder));
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(AppFolder, "appsettings.json")));
        logs.Clear();
        await Run(Apps(x => { x.SettingsFile = "legacy.config"; x.AllowedSettings = ["Day", "ConnectionStrings:*"]; }), "raw", Set(("Day", "xml & copied"), ("ConnectionStrings:Main", "Server=new")));
        Assert.Contains("value=\"xml &amp; copied\"", Log); Assert.Contains("connectionString=\"Server=new\"", Log);
    }
    [Fact] public void Edited_json_keeps_types_and_other_values()
    {
        var file = Path.GetTempFileName(); File.WriteAllText(file, "{ /* c */ \"A\": { \"N\": 1, \"B\": true, \"S\": \"x\", \"L\": [1, 2], \"Keep\": null }, }");
        try
        {
            ApplicationCopy.Edit(file, Set(("a:n", "5"), ("A:B", "false"), ("A:S", "7"), ("A:L:1", 9), ("New:Key", "v")));
            Assert.Equal("""{"A":{"N":5,"B":false,"S":"7","L":[1,9],"Keep":null},"New":{"Key":"v"}}""", JsonSerializer.Serialize(JsonDocument.Parse(File.ReadAllText(file))));
        }
        finally { File.Delete(file); }
        Assert.Equal("application_settings_file_missing", Assert.Throws<JobExecutionException>(() => ApplicationCopy.Create(AppFolder, "../x.json", Set(), default)).Code);
    }
    [Fact] public async Task Spans_of_the_application_join_the_job_trace_without_data()
    {
        var spans = new ConcurrentQueue<Activity>(); var source = Worker.Activities.Name;
        using var listener = new ActivityListener { ShouldListenTo = s => s.Name == source, Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded, ActivityStopped = spans.Enqueue };
        ActivitySource.AddActivityListener(listener);
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var database = Environment.GetEnvironmentVariable("TEST_DATABASE_MSSQL") ?? Environment.GetEnvironmentVariable("TEST_MSSQL");
        ActivityTraceId trace;
        using (var parent = Worker.Activities.StartActivity("job.execute")!)
        {
            trace = parent.TraceId;
            await Run(Apps(), "trace", null, 60, database is null ? [$"http://127.0.0.1:{port}/"] : [$"http://127.0.0.1:{port}/", database]);
        }
        var mine = spans.Where(x => x.TraceId == trace).ToList();
        Assert.Contains(mine, x => x.OperationName == "app.main");
        Assert.Contains(mine, x => x.OperationName == "System.Net.Http" && (string?)x.GetTagItem("http.response.status_code") == "204");
        if (database is not null)
        {
            Assert.Contains(mine, x => x.OperationName == "sql.command" && x.Status != ActivityStatusCode.Error && (string?)x.GetTagItem("db.operation.name") == "SELECT");
            Assert.Contains(mine, x => x.OperationName == "sql.command" && x.Status == ActivityStatusCode.Error);
        }
        Assert.DoesNotContain(mine, x => x.OperationName.Contains("secret") || x.TagObjects.Any(t => t.Value?.ToString()?.Contains("secret") == true));
    }
    [Fact] public async Task Messages_of_an_application_that_ends_at_once_are_not_lost()
    {
        // A busy host: every pool thread is blocked for a while, so the application has often exited before its connection is handled.
        using var stop = new CancellationTokenSource();
        var busy = Enumerable.Range(0, Environment.ProcessorCount * 4).Select(_ => Task.Run(async () => { while (!stop.IsCancellationRequested) { Thread.Sleep(150); await Task.Yield(); } })).ToArray();
        try
        {
            var runs = Enumerable.Range(0, 24).Select(async _ => { var own = new ApplicationTests(); await own.Run(Apps(), "strict"); return own.Log; });
            Assert.All(await Task.WhenAll(runs), x => Assert.Contains("day=from-file", x));
        }
        finally { await stop.CancelAsync(); await Task.WhenAll(busy); }
    }
    [Fact] public async Task Hook_does_not_reach_programs_started_by_the_application()
    {
        await Run(Apps(), "child"); Assert.DoesNotContain("RUNNER_HOOK", Log); Assert.DoesNotContain("STARTUP_HOOKS", Log);
    }
    [Fact] public async Task Crash_keeps_the_exception_and_fails_the_job()
    {
        var e = await Assert.ThrowsAsync<JobExecutionException>(() => Run(Apps(), "crash"));
        Assert.StartsWith("process_exit_", e.Code); Assert.Contains("unhandled", Log);
    }
    [Fact] public async Task Output_arrives_while_running_and_survives_a_timeout()
    {
        var run = Run(Apps(), "slow", timeout: 6);
        for (var i = 0; i < 45 && !Log.Contains("first"); i++) await Task.Delay(100);
        Assert.Contains("first", Log); Assert.False(run.IsCompleted);
        Assert.Equal("process_timeout", (await Assert.ThrowsAsync<JobExecutionException>(() => run)).Code);
    }
    [Fact] public async Task Long_output_stays_within_the_journal_limit_and_keeps_the_end()
    {
        Assert.Equal("process_exit_3", (await Assert.ThrowsAsync<JobExecutionException>(() => Run(Apps(), "chatty"))).Code);
        Assert.InRange(logs.Count, 2, 199); Assert.All(logs, x => Assert.InRange(x.Message.Length, 1, 4000));
        Assert.Contains("line 0 ", logs.First().Message); Assert.EndsWith("the very last line", logs.Last().Message);
        Assert.Contains("lines are missing here", Log);
    }
    [Theory] [InlineData(2100)] [InlineData(3900)] [InlineData(9)]
    public async Task Last_line_is_kept_for_every_line_length(int length)
    {
        var entries = new List<string>();
        await using (var log = new ApplicationLog((_, text, _) => { lock (entries) entries.Add(text); return Task.CompletedTask; }))
        {
            for (var i = 0; i < 2000; i++) log.Add(i % 2 == 0 ? "Information" : "Warning", new string('x', length));
            log.Add("Information", "the very last line");
        }
        Assert.EndsWith("the very last line", entries[^1]); Assert.InRange(entries.Count, 1, 199); Assert.All(entries, x => Assert.InRange(x.Length, 1, 4000));
    }
    [Fact] public async Task Failing_log_writes_do_not_fail_the_application()
    {
        var result = await Apps().ExecuteAsync(new("app", ["host"]), new JobContext(Guid.NewGuid(), "{}", 1) { WriteLogAsync = (_, _, _) => throw new InvalidOperationException("database down") }, default);
        Assert.Equal(0, result.ExitCode);
    }
    [Theory]
    [InlineData("Report:Day", true)] [InlineData("report:day", true)] [InlineData("Report:A:B", true)]
    [InlineData("Report", false)] [InlineData("Reporting:Day", false)] [InlineData("PATH", false)] [InlineData("DOTNET_STARTUP_HOOKS", false)] [InlineData("Report:Day=x", false)] [InlineData("Report::Day", false)]
    public void Only_allowed_settings_are_accepted(string name, bool valid) => Assert.Equal(valid, Valid(Apps(), new("app", null, 60, Set((name, "x")))));
    [Fact] public void Settings_are_scalar_and_bounded()
    {
        Assert.True(Valid(Apps(), new("app", null, 60, Set(("Report:Count", 5), ("Report:On", true)))));
        Assert.False(Valid(Apps(), new("app", null, 60, Set(("Report:Day", new[] { 1 })))));
        Assert.False(Valid(Apps(), new("app", null, 60, Set(("Report:Day", new string('x', 4097))))));
        Assert.False(Valid(Apps(x => x.AllowedSettings = []), new("app", null, 60, Set(("Report:Day", "x")))));
    }
}
