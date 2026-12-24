using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine.Packaging;

namespace Runner.Engine;

public sealed class ExecutionOptions
{
    public string Isolation { get; set; } = "Process";
    public string ExecutorAssembly { get; set; } = "";
}

public sealed record ChildRequest(Guid JobId, int Attempt, string Payload, string? Directory, string? EntryAssembly,
    string? EntryType, string? Source, OperationOptions Operations, string ProtocolToken, string? TraceParent = null);
public sealed record ChildMessage(string Kind, string? Data, string? Level = null, long? Id = null, string? Op = null);

/// <summary>Host-call replies written to the child's stdin: <c>host:{id}:{ok|err|cancelled}:{base64}</c>.</summary>
public static class HostCallProtocol
{
    public const int MaxCalls = 2000;
    /// <summary>Longest child protocol line the parent accepts.</summary>
    public const int MaxLineChars = 3 * 1024 * 1024;
    // Lines are read by the parent's JSON reader, never rendered: escaping only what JSON requires keeps a host request
    // (at most 1 MiB of valid JSON) within twice its size, so it cannot exceed MaxLineChars.
    private static readonly JsonSerializerOptions Lines = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    /// <summary>One child protocol line: <c>{token}:{json}</c>.</summary>
    public static string Frame(string token, ChildMessage message) => token + ":" + JsonSerializer.Serialize(message, Lines);
    public static string Reply(long id, string status, string data) => $"host:{id}:{status}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(data))}";
    public static bool TryParse(string line, out long id, out string status, out string data)
    {
        id = 0; status = data = "";
        var parts = line.Split(':', 4);
        if (parts.Length != 4 || parts[0] != "host" || !long.TryParse(parts[1], out id)) return false;
        status = parts[2];
        try { data = Encoding.UTF8.GetString(Convert.FromBase64String(parts[3])); } catch (FormatException) { return false; }
        return true;
    }
}

/// <summary>Crash/timeout isolation for trusted code. It does not restrict OS permissions or network access.</summary>
public sealed class IsolatedExecutor(IOptions<ExecutionOptions> options, IOptions<OperationOptions> operations, ApplicationCatalog? applications = null, ConnectionCatalog? connections = null)
{
    public bool Enabled => options.Value.Isolation == "Process";

    public async Task ExecuteAsync(JobContext context, string? directory, PackageInfo? package, string? source, CancellationToken ct)
    {
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        var trace = Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current : null; // job.execute, when traced
        var resources = applications is null ? operations.Value : await applications.LoadAsync(ct);
        if (connections is not null) resources = await connections.ResolveAsync(resources, ct);
        var request = new ChildRequest(context.JobId, context.Attempt, context.Payload, directory,
            package?.EntryAssembly, package?.EntryType, source, resources, token, trace?.Id);
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable"))
        { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(options.Value.ExecutorAssembly);
        start.ArgumentList.Add("--execute-child");
        var inherited = new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" }
            .Select(x => (Key: x, Value: Environment.GetEnvironmentVariable(x))).ToArray();
        start.Environment.Clear();
        foreach (var item in inherited) if (item.Value is not null) start.Environment[item.Key] = item.Value;
        var temporary = Path.Combine(Path.GetTempPath(), "runner-executor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary); start.WorkingDirectory = temporary;
        using var process = new Process { StartInfo = start };
        string? failure = null;
        bool finished = false;
        using var stdin = new SemaphoreSlim(1);
        try
        {
            ct.ThrowIfCancellationRequested(); process.Start();
            using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var output = ReadOutput();
            var errors = DrainErrors();
            async Task ReadOutput()
            {
                int records = 0, hostCalls = 0, spans = 0; long ordinaryBytes = 0;
                await foreach (var line in Lines(process.StandardOutput, io.Token))
                {
                    if (!line.StartsWith(token + ":", StringComparison.Ordinal)) continue;
                    var message = JsonSerializer.Deserialize<ChildMessage>(line[(token.Length + 1)..])
                        ?? throw new JobExecutionException("executor_protocol_invalid");
                    if (message.Kind == "host")
                    {
                        // Host calls run parent-side with the parent's lease-fenced context; the child never sees the DB.
                        if (++hostCalls > HostCallProtocol.MaxCalls) throw new JobExecutionException("host_call_limit");
                        if (message.Id is not { } id || message.Op is null) throw new JobExecutionException("executor_protocol_invalid");
                        string reply;
                        try
                        {
                            if (context.InvokeHostAsync is null) throw new JobExecutionException("host_operation_unknown");
                            reply = HostCallProtocol.Reply(id, "ok", await context.InvokeHostAsync(message.Op, message.Data ?? "null", io.Token));
                        }
                        catch (RunnerOperationException e) { reply = HostCallProtocol.Reply(id, "err", e.Code); }
                        catch (OperationCanceledException) { reply = HostCallProtocol.Reply(id, "cancelled", ""); }
                        catch (Exception) { reply = HostCallProtocol.Reply(id, "err", "host_operation_failed"); }
                        await stdin.WaitAsync(io.Token);
                        try { await process.StandardInput.WriteLineAsync(reply.AsMemory(), io.Token); await process.StandardInput.FlushAsync(io.Token); }
                        finally { stdin.Release(); }
                        continue;
                    }
                    if (message.Kind == "span")
                    {
                        // Own budget, outside the record limit; surplus spans are dropped, never failing the job.
                        if (++spans <= ChildSpans.MaxSpans) ChildSpans.Recreate(trace, message.Data);
                        continue;
                    }
                    ordinaryBytes += line.Length;
                    if (++records > 205 || ordinaryBytes > 2 * 1024 * 1024) throw new JobExecutionException("executor_output_limit");
                    if (message.Kind == "log" && context.WriteLogAsync is not null)
                        await context.WriteLogAsync(message.Level ?? "Information", message.Data ?? "", io.Token);
                    else if (message.Kind == "result") context.ReportResult?.Invoke(message.Data ?? "null");
                    else if (message.Kind == "error") failure = ErrorCodes.Safe(message.Data);
                    else if (message.Kind == "finished") finished = true;
                }
            }
            async Task DrainErrors()
            {
                // Never persist exception text or arbitrary stderr, which may contain secrets.
                await foreach (var _ in Lines(process.StandardError, io.Token)) { }
            }
            var payload = JsonSerializer.Serialize(request);
            if (Encoding.UTF8.GetByteCount(payload) > 1048576) throw new JobExecutionException("executor_input_limit");
            await stdin.WaitAsync(ct);
            try { await process.StandardInput.WriteLineAsync(payload.AsMemory(), ct); await process.StandardInput.FlushAsync(ct); }
            finally { stdin.Release(); }
            var exit = process.WaitForExitAsync(ct);
            // A failed pipe/log sink must also terminate the child, rather than waiting for a hung process.
            var pending = new List<Task> { exit, output, errors };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending);
                await completed;
                if (completed == exit) io.CancelAfter(TimeSpan.FromSeconds(5));
                pending.Remove(completed);
            }
            ct.ThrowIfCancellationRequested();
            if (failure is not null) throw new JobExecutionException(failure);
            if (process.ExitCode != 0 || !finished) throw new JobExecutionException("executor_process_failed");
        }
        finally
        {
            try
            {
                if (!process.HasExited && ct.IsCancellationRequested)
                {
                    try
                    {
                        await process.StandardInput.WriteLineAsync("cancel").WaitAsync(TimeSpan.FromSeconds(1));
                        await process.StandardInput.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1));
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException) { }
                }
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            PackageManager.TryDelete(temporary);
        }
    }

    private static async IAsyncEnumerable<string> Lines(StreamReader reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new char[4096]; var line = new StringBuilder(); long total = 0;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0) { if (line.Length > 0) yield return line.ToString(); yield break; }
            total += count;
            // Ordinary output is capped at 2 MiB by the reader; host-call traffic has its own call and payload limits.
            if (total > 64L * 1024 * 1024) throw new JobExecutionException("executor_output_limit");
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] == '\n') { yield return line.ToString().TrimEnd('\r'); line.Clear(); }
                else { line.Append(buffer[i]); if (line.Length > HostCallProtocol.MaxLineChars) throw new JobExecutionException("executor_output_limit"); }
            }
        }
    }
}

/// <summary>Runs module-provided source (for example a C# script) inside the isolated child and returns its JSON-serializable result.</summary>
public delegate Task<object?> ChildSourceRunner(ChildRequest request, IServiceProvider services, JobContext context, CancellationToken ct);

public static class ChildExecution
{
    /// <summary>Set once at process start by the module that owns source execution, before <see cref="RunAsync"/>.</summary>
    public static ChildSourceRunner? SourceRunner { get; set; }

    public static async Task<int> RunAsync()
    {
        // Start before the web host: this process never constructs RunnerDb or authenticates an operator.
        var input = await Console.In.ReadLineAsync();
        if (input is null || input.Length > 1048576) return 2;
        var request = JsonSerializer.Deserialize<ChildRequest>(input) ?? throw new InvalidOperationException("Missing child request");
        var inputPipe = Console.In;
        using var cancellation = new CancellationTokenSource();
        var pendingCalls = new System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<string>>();
        long nextCall = 0;
        // EOF also terminates a child whose parent crashed, without a DB heartbeat in every executor.
        var watchdog = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var command = inputPipe.ReadLine();
                    if (command is null) Environment.Exit(137);
                    if (command == "cancel") cancellation.Cancel();
                    else if (HostCallProtocol.TryParse(command, out var id, out var status, out var data) && pendingCalls.TryRemove(id, out var call))
                    {
                        if (status == "ok") call.TrySetResult(data);
                        else if (status == "cancelled") call.TrySetCanceled();
                        else call.TrySetException(new JobExecutionException(data));
                    }
                }
            }
            catch { Environment.Exit(137); }
        }) { IsBackground = true, Name = "Runner parent watchdog" };
        watchdog.Start();
        var protocol = Console.Out;
        Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null);
        var gate = new SemaphoreSlim(1);
        int logs = 0;
        async Task Send(ChildMessage message)
        {
            await gate.WaitAsync();
            try { await protocol.WriteLineAsync(HostCallProtocol.Frame(request.ProtocolToken, message)); await protocol.FlushAsync(); }
            finally { gate.Release(); }
        }
        using var spans = new ChildSpans(request.TraceParent);
        var context = new JobContext(request.JobId, request.Payload, request.Attempt)
        {
            WriteLogAsync = async (level, message, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (Interlocked.Increment(ref logs) <= 200)
                    await Send(new("log", message.Length > 4000 ? message[..4000] : message, level));
            },
            ReportResult = json =>
            {
                if (Encoding.UTF8.GetByteCount(json) > 65536) throw new JobExecutionException("executor_result_limit");
                using var parsed = JsonDocument.Parse(json);
                Send(new("result", json)).GetAwaiter().GetResult();
            },
            InvokeHostAsync = async (operation, requestJson, ct) =>
            {
                if (Encoding.UTF8.GetByteCount(requestJson) > HostOperationRegistry.MaxPayloadBytes) throw new JobExecutionException("host_payload_limit");
                using var span = spans.HostCall(operation);
                var id = Interlocked.Increment(ref nextCall);
                var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingCalls[id] = reply;
                using var registration = ct.Register(() => { pendingCalls.TryRemove(id, out _); reply.TrySetCanceled(ct); });
                await Send(new("host", requestJson, null, id, operation));
                return await reply.Task;
            }
        };
        var services = new ServiceCollection().AddLogging(x => { x.ClearProviders(); x.AddProvider(new ChildLogProvider(context)); });
        services.AddSingleton<IOptions<OperationOptions>>(Options.Create(request.Operations));
        services.AddSingleton<DatabaseCommands>(); services.AddSingleton<ApplicationCommands>();
        await using var provider = services.BuildServiceProvider();
        try
        {
            if (request.Source is not null)
            {
                // Source execution (for example Roslyn scripting) is provided by a module registered before the child starts.
                var runner = ChildExecution.SourceRunner ?? throw new JobExecutionException("executor_source_runner_unavailable");
                var result = await runner(request, provider, context, cancellation.Token);
                context.ReportResult(JsonSerializer.Serialize(result));
            }
            else
            {
                var entry = PackageArchive.Inspect(request.Directory!, request.EntryAssembly!, request.EntryType);
                try
                {
                    var plugin = (IRunnerPlugin)ActivatorUtilities.CreateInstance(provider, entry.EntryType);
                    try { await plugin.ExecuteAsync(context, cancellation.Token); }
                    finally { if (plugin is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync(); else if (plugin is IDisposable disposable) disposable.Dispose(); }
                }
                finally { entry.Context.Unload(); }
            }
            await spans.FlushAsync(Send, "succeeded");
            await Send(new("finished", null)); return 0;
        }
        catch (Exception e)
        {
            var code = e is RunnerOperationException business ? business.Code : "handler_failed";
            await spans.FlushAsync(Send, ErrorCodes.Safe(code));
            await Send(new("error", code)); return 1;
        }
    }
}
