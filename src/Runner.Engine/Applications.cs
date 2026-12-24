using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Runner.Contracts;
namespace Runner.Engine;

public sealed class ApplicationDefinition
{
    public string FileName { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string[] Arguments { get; set; } = [];
    public bool AllowAdditionalArguments { get; set; }
    public Dictionary<string, string> Environment { get; set; } = [];
    /// <summary>Configuration keys a job may set: exact names (<c>Report:Day</c>) or a whole section (<c>Report:*</c>).</summary>
    public string[] AllowedSettings { get; set; } = [];
    /// <summary>
    /// Settings with a secret value: setting name → <c>secret/NAME</c> or <c>connection/NAME</c>. The value is looked up when
    /// the application starts; jobs neither contain it nor can they set these names.
    /// </summary>
    public Dictionary<string, string> SecretSettings { get; set; } = [];
    /// <summary>Loads Runner's startup hook into the .NET 6+ application: its ILogger messages and spans then reach the job.</summary>
    public bool Attach { get; set; }
    /// <summary>
    /// For applications that read only a file (relative to their folder: <c>appsettings.json</c> or <c>App.dll.config</c>):
    /// each run with settings uses a temporary copy of the folder in which this file is edited.
    /// </summary>
    public string SettingsFile { get; set; } = "";
    /// <summary>The run failed when its output holds one of these texts, whatever the exit code says. Upper and lower case count.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? FailOnOutput { get; set; }
    /// <summary>The run failed when it did not write these files; <c>*</c> and <c>?</c> work in the name. Relative to the working folder.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RequiredFiles { get; set; }
    /// <summary>A query that must confirm the result of every successful run.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResultCheck? Check { get; set; }
    /// <summary>What must be in order before the program is started.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StartCheck? Before { get; set; }
    /// <summary>One of <see cref="Runner.Engine.KeepVersions"/>; null keeps nothing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? KeepVersions { get; set; }
    /// <summary>A new version that runs after the installed one, to compare them.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ApplicationTrial? Trial { get; set; }
}

/// <summary>
/// The run failed when this query returns nothing, or its first value is empty, 0 or false. <c>@started</c> is the start of the
/// run (UTC); a parameter of the run is available under its name with <c>_</c> for other characters, for example <c>@Report_Day</c>.
/// </summary>
public sealed class ResultCheck
{
    public const int MaxLength = 2000;
    public string Connection { get; set; } = "";
    public string CommandText { get; set; } = "";
}

/// <param name="Version"><see cref="Previous"/> or null for the installed version.</param>
/// <param name="TrialOf">Set by Runner only: the job that this run of the new version is compared with.</param>
/// <param name="Settings">Configuration values for this run, limited to the application's <see cref="ApplicationDefinition.AllowedSettings"/>.</param>
public sealed record ProcessRequest(string Application, string[]? Arguments = null, int TimeoutSeconds = 300, Dictionary<string, JsonElement>? Settings = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Version = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? TrialOf = null)
{
    /// <summary>The value of <see cref="Version"/> that means the last working version instead of the installed one.</summary>
    public const string Previous = "previous";
}
public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool OutputTruncated,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? Milliseconds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, double>? Measures = null);

public sealed partial class ApplicationCommands(IOptions<OperationOptions> options, ApplicationCatalog? catalog = null, ConnectionCatalog? connections = null, DatabaseCommands? database = null)
{
    private const int MaxHookLine = 256 * 1024;
    public static string HookPath => Path.Combine(AppContext.BaseDirectory, "hooks", "Runner.AppHook.dll");

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]*(:[A-Za-z0-9_][A-Za-z0-9_.\-]*)*$")] public static partial Regex SettingName();

    private async Task<ApplicationDefinition?> FindAsync(string? name, CancellationToken ct) => name is null ? null :
        options.Value.Applications.GetValueOrDefault(name) ?? (catalog is null ? null : await catalog.FindAsync(name, ct));

    public async Task<bool> IsValidAsync(ProcessRequest? request, CancellationToken ct) => request?.TrialOf is null && IsValid(request, await FindAsync(request?.Application, ct));

    public static bool IsValid(ProcessRequest? request, ApplicationDefinition? application) => request is not null && application is not null &&
        Path.IsPathFullyQualified(application.FileName) &&
        (string.IsNullOrEmpty(application.WorkingDirectory) || Path.IsPathFullyQualified(application.WorkingDirectory)) &&
        request.Version is null or ProcessRequest.Previous && request.TimeoutSeconds is >= 1 and <= 86400 &&
        ((request.Arguments?.Length ?? 0) == 0 || application.AllowAdditionalArguments) &&
        (request.Arguments?.Length ?? 0) <= 32 && (request.Arguments?.All(a => a is not null && a.Length <= 4096 && !a.Contains('\0')) ?? true) &&
        (request.Settings?.Count ?? 0) <= 64 && (request.Settings?.All(x => Allowed(application, x.Key) && Text(x.Value) is { Length: <= 4096 } value && !value.Contains('\0')) ?? true) &&
        (request.Settings is null || request.Settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == request.Settings.Count);

    // Settings become environment variables of the application, so a name outside the administrator's list could reach
    // the loader or the runtime (PATH, DOTNET_*). A section pattern is safe because its variables always contain "__".
    private static bool Allowed(ApplicationDefinition application, string name) => !application.SecretSettings.Keys.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)) && name.Length <= 200 && SettingName().IsMatch(name) &&
        application.AllowedSettings.Any(x => x.Length > 2 && x.EndsWith(":*", StringComparison.Ordinal)
            ? name.StartsWith(x[..^1], StringComparison.OrdinalIgnoreCase) : name.Equals(x, StringComparison.OrdinalIgnoreCase));

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null
    };

    public Task<ProcessResult> RunAsync(string application, string[]? arguments = null, CancellationToken cancellationToken = default) =>
        RunAsync(new ProcessRequest(application, arguments), cancellationToken);

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        var definition = await FindAsync(request.Application, ct);
        if (definition is null || !IsValid(request, definition)) throw new JobExecutionException("invalid_application_operation");
        return await RunAsync(definition, request, null, null, ct);
    }

    /// <summary>Runs the application and sends its output to the job log while it runs. Its rules, the check of its result and its kept versions apply.</summary>
    public async Task<ProcessResult> ExecuteAsync(ProcessRequest request, JobContext context, CancellationToken ct)
    {
        var installed = await FindAsync(request.Application, ct);
        if (installed is null || !IsValid(request, installed)) throw new JobExecutionException("invalid_application_operation");
        if (installed.Before is { } needed) await new StartChecks(database ?? new DatabaseCommands(options, connections)).RunAsync(installed, needed, context, ct);
        var versions = installed.KeepVersions is null ? null : new ApplicationVersions(options.Value, request.Application);
        if (request.Version == ProcessRequest.Previous)
        {
            var kept = versions?.Previous(Identity(installed, ct)) ?? throw new JobExecutionException("previous_version_not_kept");
            await SayAsync(context, "Information", $"Running {kept.Title} instead of the installed one", ct);
            return await FinishAsync(await AttemptAsync(versions.Use(installed, kept), request, context, ct), context, ct);
        }
        var run = await AttemptAsync(installed, request, context, ct);
        // A version that worked before has another problem, which its predecessor would have too.
        if (run.Code is { } code && installed.KeepVersions == KeepVersions.Automatic && Broken(code) && run.Facts is { } facts && ApplicationVersions.Identity(facts) is var id &&
            versions!.Previous(id) is { } before && versions.List().TrueForAll(x => x.Id != id))
        {
            var failed = facts.FirstOrDefault(x => x.Key.StartsWith(RunFacts.Version, StringComparison.Ordinal)).Value;
            var detail = $"The new version{(failed is null ? "" : " " + failed)} failed with {code}; {before.Title} did the work";
            await SayAsync(context, "Warning", $"The installed version is new and failed with {code}. Trying {before.Title}", ct);
            var second = await AttemptAsync(versions.Use(installed, before), request, context, ct);
            // When both fail, the cause lies elsewhere and the installed version's error is the one to look at.
            if (second.Code is null)
            {
                if (context.InvokeHostAsync is { } invoke) await invoke(ApplicationRuns.OperationName, JsonSerializer.Serialize(new ApplicationRuns.Request(detail), JsonSerializerOptions.Web), ct);
                return await FinishAsync(second, context, ct);
            }
        }
        if (run.Code is null && versions is not null && run.Facts is { } worked)
            try { if (await Task.Run(() => versions.Keep(installed, worked, DateTime.UtcNow, ct), ct) is { } said) await SayAsync(context, "Information", said, ct); }
            // The application has finished its work; a full disk must not make Runner repeat it.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RunnerOperationException) { await SayAsync(context, "Warning", "This version could not be kept: " + e.GetType().Name, ct); }
        return await FinishAsync(run, context, ct);
    }

    /// <summary>Runs the new version of an application with the values of a real run. Only the outcome matters: nothing is kept, checked or reported.</summary>
    /// <returns>No result when the program did not come to an end.</returns>
    public async Task<(ProcessResult? Result, string? Code)> TryAsync(ProcessRequest request, JobContext context, CancellationToken ct)
    {
        if (await FindAsync(request.Application, ct) is not { Trial: { } trial } installed) throw new JobExecutionException("trial_not_set_up");
        var definition = ApplicationVersions.Move(installed, Path.GetDirectoryName(installed.FileName)!, Path.GetDirectoryName(trial.FileName)!);
        definition.FileName = trial.FileName; definition.RequiredFiles = null; definition.Check = null;
        var names = new HashSet<string>(trial.Settings.Keys.Concat(trial.SecretSettings.Keys), StringComparer.OrdinalIgnoreCase);
        foreach (var name in definition.SecretSettings.Keys.Where(names.Contains).ToList()) definition.SecretSettings.Remove(name);
        foreach (var (name, reference) in trial.SecretSettings) definition.SecretSettings[name] = reference;
        definition.AllowedSettings = [.. definition.AllowedSettings, .. trial.Settings.Keys];
        var settings = (request.Settings ?? []).Where(x => !names.Contains(x.Key)).ToDictionary();
        foreach (var (name, value) in trial.Settings) settings[name] = JsonSerializer.SerializeToElement(value);
        if (!IsValid(request with { Settings = settings }, definition)) throw new JobExecutionException("invalid_application_operation");
        var run = await AttemptAsync(definition, request with { Settings = settings }, context, ct);
        return (run.Result, run.Code);
    }

    private sealed record Attempt(ProcessResult? Result, string? Code, ApplicationLog Log, Dictionary<string, string>? Facts);

    /// <summary>One start of one version, with the application's rules and the check of its result.</summary>
    private async Task<Attempt> AttemptAsync(ApplicationDefinition definition, ProcessRequest request, JobContext context, CancellationToken ct)
    {
        await using var log = new ApplicationLog(context.WriteLogAsync);
        Task<Dictionary<string, string>?> facts = Task.FromResult<Dictionary<string, string>?>(null); ProcessResult? result = null; string? code = null;
        var began = DateTime.UtcNow; var timer = Stopwatch.StartNew();
        // Read while the application runs, so that nothing waits for it.
        try { result = await RunAsync(definition, request, log, () => facts = Task.Run(() => ReportFactsAsync(definition, context, ct), CancellationToken.None), ct); }
        catch (JobExecutionException e) { code = e.Code; }
        finally { try { await facts.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { } }
        if (result is not null)
        {
            result = result with { Milliseconds = Math.Round(timer.Elapsed.TotalMilliseconds) };
            // The application's own rules matter where it says that everything went well.
            if (result.ExitCode != 0) code = "process_exit_" + result.ExitCode.ToString(CultureInfo.InvariantCulture);
            else if (log.Broken is null && definition.Check is { } check) await CheckAsync(check, request, began, log, ct);
            if (code is null && log.Broken is { } broken) { log.Add("Error", broken.Text); code = broken.Code; }
        }
        await log.DisposeAsync();
        return new(result is null ? null : result with { Measures = log.Counts() }, code, log, facts.IsCompletedSuccessfully ? facts.Result : null);
    }

    private static async Task<ProcessResult> FinishAsync(Attempt run, JobContext context, CancellationToken ct)
    {
        if (run.Result is not null) await ReportAsync(run.Log, context, ct);
        return run.Code is null ? run.Result! : throw new JobExecutionException(run.Code);
    }

    /// <summary>Failures that a broken version can cause. A time limit is left out: starting again would double the time.</summary>
    private static bool Broken(string code) => code.StartsWith("process_exit_", StringComparison.Ordinal) || code is "process_start_failed" or "application_not_installed" or "output_shows_failure" or "expected_file_missing" or "result_check_failed";

    /// <summary>The identity of the installed files, or null when they cannot be read.</summary>
    public static string? Identity(ApplicationDefinition definition, CancellationToken ct)
    { try { return ApplicationVersions.Identity(ProgramFacts.Collect(definition, ct)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } }

    private static Task SayAsync(JobContext context, string level, string text, CancellationToken ct) => context.WriteLogAsync is { } write ? write(level, text, ct) : Task.CompletedTask;

    [GeneratedRegex(@"(?<!@)@([A-Za-z_][A-Za-z0-9_]*)")] private static partial Regex Parameter();

    /// <summary>Asks the database whether the run did its work.</summary>
    private async Task CheckAsync(ResultCheck check, ProcessRequest request, DateTime began, ApplicationLog log, CancellationToken ct)
    {
        var known = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in request.Settings ?? []) known[NoWord().Replace(name, "_")] = Text(value);
        // Whole seconds, because the database may keep fewer digits.
        known["started"] = began.AddTicks(-(began.Ticks % TimeSpan.TicksPerSecond));
        var used = Parameter().Matches(check.CommandText).Select(x => x.Groups[1].Value).Distinct().Where(known.ContainsKey).ToDictionary(x => x, x => known[x]);
        var types = used.Where(x => x.Value is DateTime).ToDictionary(x => x.Key, _ => "DateTime");
        var query = new DatabaseRequest(check.Connection, check.CommandText, JsonSerializer.SerializeToElement(used), "scalar", 60, ParameterTypes: types);
        for (var attempt = 1; ; attempt++)
            try
            {
                var answer = (await (database ?? new DatabaseCommands(options, connections)).RunAsync(query, ct)).Scalar;
                if (answer is null or false or "" || (answer is IConvertible and not (string or char or DateTime) && Convert.ToDecimal(answer, CultureInfo.InvariantCulture) == 0))
                    log.Break("result_check_failed", $"The check of the result found nothing in the database (answer: {answer switch { null => "no row or empty", "" => "empty", _ => Convert.ToString(answer, CultureInfo.InvariantCulture) }})");
                return;
            }
            catch (JobExecutionException) when (attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(3), ct); } // The work itself must not be repeated because of a short interruption.
            catch (JobExecutionException e) { log.Break("result_check_not_possible", $"The program ended well, but its result could not be checked in the database: {e.Code}"); return; }
    }
    [GeneratedRegex("[^A-Za-z0-9_]")] private static partial Regex NoWord();

    /// <summary>An isolated child has no catalog: its parent resolved everything into the options.</summary>
    private async Task<(string Value, string[] Hidden)?> SecretAsync(string reference, CancellationToken ct) =>
        await (connections ?? new ConnectionCatalog(options, Options.Create(new ConnectorOptions()))).SecretAsync(reference, ct);

    private static async Task ReportAsync(ApplicationLog log, JobContext context, CancellationToken ct)
    {
        if (context.InvokeHostAsync is not { } invoke) return;
        // The application has finished its work: a problem with its statistics must not make Runner repeat it.
        try { await invoke(RunMeasureOperation.OperationName, JsonSerializer.Serialize(new RunMeasureOperation.Request(log.Measures, [.. log.Warnings.Values]), JsonSerializerOptions.Web), ct); }
        catch (RunnerOperationException) { }
    }

    /// <summary>Tells the worker which files and stored values this run uses. A problem here never changes the outcome of the job.</summary>
    private static async Task<Dictionary<string, string>?> ReportFactsAsync(ApplicationDefinition definition, JobContext context, CancellationToken ct)
    {
        Dictionary<string, string>? facts = null;
        try
        {
            facts = ProgramFacts.Collect(definition, ct);
            if (context.InvokeHostAsync is { } invoke)
                await invoke(RunFactsOperation.OperationName, JsonSerializer.Serialize(new RunFactsOperation.Request(facts, [.. definition.SecretSettings.Values]), JsonSerializerOptions.Web), ct);
        }
        catch (Exception) { } // An unreadable file or a closed connection: the comparison is left out.
        return facts;
    }

    private async Task<ProcessResult> RunAsync(ApplicationDefinition definition, ProcessRequest request, ApplicationLog? log, Action? starting, CancellationToken ct)
    {
        starting?.Invoke();
        if (!File.Exists(definition.FileName) || (!string.IsNullOrEmpty(definition.WorkingDirectory) && !Directory.Exists(definition.WorkingDirectory)))
            throw new JobExecutionException("application_not_installed");
        var fileName = definition.FileName;
        var folder = string.IsNullOrEmpty(definition.WorkingDirectory) ? Path.GetDirectoryName(definition.FileName)! : definition.WorkingDirectory;
        var arguments = definition.Arguments.Concat(request.Arguments ?? []);
        var values = new Dictionary<string, JsonElement>(request.Settings ?? []); var hidden = new List<string>();
        foreach (var (name, reference) in definition.SecretSettings)
        {
            if (await SecretAsync(reference, ct) is not var (value, hide)) throw new JobExecutionException("application_secret_not_configured");
            values[name] = JsonSerializer.SerializeToElement(value); hidden.AddRange(hide);
        }
        log?.Hide(hidden); log?.FailOn(definition.FailOnOutput ?? []);
        var settings = values.ToDictionary(x => x.Key, x => Text(x.Value)!);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        ApplicationCopy? copy = null;
        try
        {
            if (definition.SettingsFile.Length > 0 && values.Count > 0)
            {
                copy = await Task.Run(() => ApplicationCopy.Create(folder, definition.SettingsFile, values, timeout.Token), timeout.Token);
                (fileName, arguments, folder) = (copy.Relocate(fileName), arguments.Select(copy.Relocate).ToArray(), copy.Folder);
                settings = [];
            }
            var start = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            // Do not leak the worker's credentials into child processes.
            start.Environment.Clear();
            if (OperatingSystem.IsWindows())
                foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
                    if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
            foreach (var entry in definition.Environment) start.Environment[entry.Key] = entry.Value;
            // The .NET host reads these after appsettings.json, from the first line of the application on.
            foreach (var setting in settings) start.Environment[setting.Key.Replace(":", "__", StringComparison.Ordinal)] = setting.Value;
            var trace = log is not null && Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current : null; // job.execute, when traced
            if (trace is not null) start.Environment["TRACEPARENT"] = trace.Id;
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var hook = log is not null && definition.Attach ? OpenHook(start, settings, log) : null;
            var before = log is null ? [] : (definition.RequiredFiles ?? []).ToDictionary(x => x, x => Written(folder, x));
            var result = await RunAsync(start, hook, log, trace, timeout, ct);
            foreach (var (file, old) in before)
                if (Written(folder, file).All(old.Contains)) log!.Break("expected_file_missing", $"The run did not write the expected file {file}");
            return hidden.Count == 0 ? result : result with { StandardOutput = ApplicationLog.Hide(result.StandardOutput, hidden), StandardError = ApplicationLog.Hide(result.StandardError, hidden) };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new JobExecutionException("process_timeout"); }
        finally { copy?.Dispose(); }
    }

    /// <summary>The files a rule means, with size and time. Comparing with the state before the run needs no equal clocks on a network folder.</summary>
    private static HashSet<(string, long, DateTime)> Written(string folder, string file)
    {
        try
        {
            var path = Path.Combine(folder, file); var parent = new DirectoryInfo(Path.GetDirectoryName(path)!);
            return !parent.Exists ? [] : [.. parent.EnumerateFiles().Where(x => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(Path.GetFileName(path), x.Name, OperatingSystem.IsWindows())).Select(x => (x.Name, x.Length, x.LastWriteTimeUtc))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private static async Task<ProcessResult> RunAsync(ProcessStartInfo start, NamedPipeServerStream? hook, ApplicationLog? log, Activity? trace, CancellationTokenSource timeout, CancellationToken ct)
    {
        using var process = new Process { StartInfo = start };
        try { if (!process.Start()) throw new JobExecutionException("process_start_failed"); }
        catch (System.ComponentModel.Win32Exception) { throw new JobExecutionException("process_start_failed"); }
        using var hookStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var relayed = hook is null ? Task.CompletedTask : ReadHookAsync(hook, log!, trace, hookStop.Token);
        var output = Capture(process.StandardOutput, log, "Information", timeout.Token);
        var error = Capture(process.StandardError, log, "Warning", timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            // Everything the application sent is already in the pipe, even when its connection has not been accepted yet.
            hookStop.CancelAfter(TimeSpan.FromSeconds(5));
            if (hook is { IsConnected: false }) await ReleaseHookAsync(start.Environment["RUNNER_HOOK_PIPE"]!);
            await relayed;
            var stdout = await output; var stderr = await error;
            return new(process.ExitCode, stdout.Text, stderr.Text, stdout.Truncated || stderr.Truncated);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(cleanup.Token); } catch (OperationCanceledException) { }
            try { await Task.WhenAll(output, error, relayed); } catch (OperationCanceledException) { }
            if (ct.IsCancellationRequested) throw;
            throw new JobExecutionException("process_timeout");
        }
    }

    private static async Task<(string Text, bool Truncated)> Capture(StreamReader reader, ApplicationLog? log, string level, CancellationToken ct)
    {
        var text = new StringBuilder(); var buffer = new char[2048]; bool truncated = false; int size;
        var line = new StringBuilder();
        try
        {
            while ((size = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                int take = Math.Min(size, 8192 - text.Length); if (take < size) truncated = true;
                text.Append(buffer, 0, take);
                if (log is null) continue;
                for (var i = 0; i < size; i++)
                {
                    if (buffer[i] is not '\n') line.Append(buffer[i]);
                    if (buffer[i] is '\n' || line.Length >= ApplicationLog.MaxEntry) Flush();
                }
            }
        }
        finally { Flush(); }
        return (text.ToString(), truncated);

        void Flush()
        {
            if (line.Length > 0 && line[^1] == '\r') line.Length--;
            if (line.Length > 0) log!.Add(level, line.ToString());
            line.Clear();
        }
    }

    // ---- Startup hook ----------------------------------------------------------------------------------------------

    private static NamedPipeServerStream? OpenHook(ProcessStartInfo start, Dictionary<string, string> settings, ApplicationLog log)
    {
        if (!File.Exists(HookPath)) { log.Add("Warning", "Runner's startup hook is not installed; only console output is recorded"); return null; }
        if (TargetMajor(start) is { } major and < 6) { log.Add("Warning", $"Attaching needs .NET 6 or later and this application targets {major}; only console output is recorded"); return null; }
        var name = "runner-app-" + Guid.NewGuid().ToString("N");
        // On Unix an absolute name is a socket path: the application's own TMPDIR may differ.
        if (!OperatingSystem.IsWindows()) name = Path.Combine(Path.GetTempPath(), name);
        var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        if (start.Environment.TryGetValue("DOTNET_STARTUP_HOOKS", out var previous) && !string.IsNullOrEmpty(previous)) start.Environment["RUNNER_HOOK_PREVIOUS"] = previous;
        start.Environment["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(previous) ? HookPath : HookPath + Path.PathSeparator + previous;
        start.Environment["RUNNER_HOOK_PIPE"] = name;
        if (settings.Count > 0) start.Environment["RUNNER_HOOK_SETTINGS"] = JsonSerializer.Serialize(settings);
        return server;
    }

    /// <summary>The runtime major version from <c>App.runtimeconfig.json</c>, or null when it is unknown (single file, not .NET).</summary>
    private static int? TargetMajor(ProcessStartInfo start)
    {
        var program = Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? start.ArgumentList.FirstOrDefault(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) : start.FileName;
        return program is null ? null : TargetMajor(Path.Combine(start.WorkingDirectory, program));
    }

    public static int? TargetMajor(string program)
    {
        // Linux programs have no extension, and a dot in "Company.App" is not one.
        var stem = Path.GetExtension(program).ToLowerInvariant() is ".exe" or ".dll" ? program[..^4] : program;
        var file = stem + ".runtimeconfig.json";
        try
        {
            if (!File.Exists(file)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            return json.RootElement.GetProperty("runtimeOptions").TryGetProperty("tfm", out var tfm) && tfm.GetString() is { } text &&
                Regex.Match(text, @"^net(?:coreapp)?(\d+)\.") is { Success: true } match ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Ends the wait for an application that has exited. Connections are accepted in order, so one the application made is
    /// still read first; without one, this empty connection is accepted and closed instead.
    /// </summary>
    private static async Task ReleaseHookAsync(string name)
    {
        try { await using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous); await client.ConnectAsync(200); }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { } // the application's own connection is in use
    }

    private sealed record HookMessage(string? Kind, string? Level, DateTime Time, string? Text, JsonElement Span, long? Sql, long? Http);

    private static async Task ReadHookAsync(NamedPipeServerStream pipe, ApplicationLog log, Activity? trace, CancellationToken ct)
    {
        var spans = 0;
        try
        {
            await pipe.WaitForConnectionAsync(ct);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var line = new StringBuilder(); var buffer = new char[4096]; int size; var skip = false;
            while ((size = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
                for (var i = 0; i < size; i++)
                {
                    if (buffer[i] != '\n') { if (line.Length < MaxHookLine) line.Append(buffer[i]); else skip = true; continue; }
                    if (!skip) Receive(line.ToString());
                    line.Clear(); skip = false;
                }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { } // the application ended or never connected

        void Receive(string json)
        {
            HookMessage? message;
            try { message = JsonSerializer.Deserialize<HookMessage>(json, JsonSerializerOptions.Web); } catch (JsonException) { return; }
            if (message is { Kind: "log", Text: { } text })
                log.Add(message.Level is "Error" or "Critical" ? "Error" : message.Level == "Warning" ? "Warning" : "Information",
                    $"{message.Time:HH:mm:ss.fff} {message.Level} {text}");
            else if (message is { Kind: "stats", Sql: >= 0, Http: >= 0 }) { log.Measure(UsualRuns.SqlCommands, message.Sql.Value); log.Measure(UsualRuns.HttpRequests, message.Http.Value); }
            else if (message is { Kind: "span", Span.ValueKind: JsonValueKind.Object } && ++spans <= ChildSpans.MaxSpans) ChildSpans.Recreate(trace, message.Span.GetRawText());
        }
    }
}
