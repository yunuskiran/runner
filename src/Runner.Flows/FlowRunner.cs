using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>
/// Interprets a flow inside one job attempt. Side-effecting leaf actions (http, database, mail) are checkpointed
/// with lease-fenced writes, so a retried attempt replays their recorded outputs instead of repeating them. Containers
/// (condition, foreach, scope, switch, parallel), variables and compose are recomputed deterministically from those outputs.
/// Delivery to external systems remains at least once: a crash between a side effect and its checkpoint repeats that one action.
/// <para>
/// A step that waits (delay, long retry back-off, wait, child flow) records what it waits for and suspends the job; the run
/// later starts over and replays up to that step. A failure caught by a scope is recorded too: replaying such a list is
/// "frozen", meaning it only rebuilds recorded outputs and stops at the first step that never completed.
/// </para>
/// </summary>
public sealed class FlowRunner(FlowConnectors connectors, DatabaseCommands database, FlowSignals? signals = null, FlowLauncher? launcher = null, ClusterClock? clock = null)
{
    public const int MaxChildDepth = 5;
    private static readonly TimeSpan ChildPoll = TimeSpan.FromMinutes(5);
    public const int MaxForeachItems = 10000, MaxCheckpointBytes = 256 * 1024;
    private static readonly string[] Checkpointed = ["http", "database", "mail", "wait", "flow"];

    public async Task<JsonObject> RunAsync(FlowDocument flow, JsonNode? input, JobContext context, CancellationToken ct, int depth = 0)
    {
        IReadOnlyDictionary<string, string> saved = flow.Checkpoints && context.LoadCheckpointsAsync is { } load
            ? await load(ct) : new Dictionary<string, string>();
        var run = new Run(flow.Checkpoints ? context.SaveCheckpointAsync : null, saved, context, clock, depth,
            flow.All().Any(x => x.Type == "scope"));
        var scope = new FlowScope(input, context.JobId);
        try
        {
            await RunListAsync(flow.Actions, scope, "", run, false, ct);
            var result = new JsonObject { ["status"] = "Succeeded", ["executedActions"] = run.Executed, ["replayedActions"] = run.Replayed };
            if (flow.Output is not null)
                try { result["output"] = FlowTemplate.Evaluate(flow.Output, scope); }
                catch (FlowValidationException) { throw new JobExecutionException("flow_output_invalid"); }
            return result;
        }
        catch (FlowSuspended e) { throw new JobSuspendedException(e.ResumeAt, e.Path); }
        catch (FlowReplayFailed e) { ExceptionDispatchInfo.Throw(e.InnerException!); throw; } // the next attempt replays the same way
        catch (FlowStepFailed e)
        {
            // The next attempt starts retry counters and scopes afresh; completed steps stay completed.
            if (flow.All().Any(x => x.Type == "scope" || FlowRetry.Of(x) is not null)) await run.SaveAsync($"#epoch{run.Epoch + 1}", new JsonObject(), ct);
            ExceptionDispatchInfo.Throw(e.InnerException!);
            throw;
        }
        finally { await run.StopRenewalsAsync(); }
    }

    /// <summary>A step gave its slot back until <paramref name="resumeAt"/>. Never caught by a flow's own scopes.</summary>
    private sealed class FlowSuspended(DateTime resumeAt, string path) : Exception("suspended")
    { public DateTime ResumeAt => resumeAt; public string Path => path; }

    /// <summary>A step failed with a stable code. The only exception a scope catches; cancellation and storage errors pass through.</summary>
    private sealed class FlowStepFailed(RunnerOperationException cause, string action) : Exception(cause.Code, cause)
    { public JsonObject Describe() => new() { ["code"] = cause.Code, ["action"] = action }; }

    /// <summary>A frozen replay reached a step that never completed.</summary>
    private sealed class FlowReplayEnd : Exception;

    /// <summary>A frozen replay could not stage a message again. No scope may catch it: going on would lose the message.</summary>
    private sealed class FlowReplayFailed(RunnerOperationException cause) : Exception(cause.Code, cause);

    private sealed class Run(Func<string, string, CancellationToken, Task>? save, IReadOnlyDictionary<string, string> saved, JobContext context, ClusterClock? clock, int depth, bool marksSends)
    {
        private int executed, replayed;
        // A retry may receive different messages, so once a receive ran, checkpoints recorded by an earlier attempt no
        // longer describe this attempt's work: later steps run live and are not recorded.
        private volatile bool live;
        public void GoLive() => live = true;
        public JobContext Context => context;
        public int Depth => depth;
        public bool MarksSends => marksSends && !live;
        public DateTime Now => clock?.UtcNow ?? DateTime.UtcNow;
        /// <summary>Counts failed attempts, so that a resumed run continues its retries and scopes while a new attempt starts them again.</summary>
        public int Epoch { get; } = Enumerable.Range(1, int.MaxValue - 1).First(n => !saved.ContainsKey($"#epoch{n}")) - 1;
        public JsonObject? Load(string key) => !live && saved.TryGetValue(key, out var json) ? JsonNode.Parse(json) as JsonObject : null;
        public Task SaveAsync(string key, JsonObject value, CancellationToken ct) => save is null || live ? Task.CompletedTask : save(key, value.ToJsonString(), ct);
        public DateTime? LoadTime(string key) => Load(key)?["resumeAt"]?.GetValue<string>() is { } text
            ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) : null;
        public int Executed => Volatile.Read(ref executed);
        public int Replayed => Volatile.Read(ref replayed);
        public bool TryReplay(string path, out JsonNode? output)
        {
            output = null;
            if (live || !saved.TryGetValue(path, out var json)) return false;
            output = JsonNode.Parse(json)?["output"]; Interlocked.Increment(ref replayed); return true;
        }
        public async Task RecordAsync(string path, JsonNode? output, CancellationToken ct)
        {
            Interlocked.Increment(ref executed);
            if (save is null || live) return;
            var json = new JsonObject { ["output"] = output?.DeepClone() }.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) > MaxCheckpointBytes) throw new JobExecutionException("flow_output_too_large");
            await save(path, json, ct);
        }
        public Task LogAsync(string level, string message, CancellationToken ct) => context.WriteLogAsync?.Invoke(level, message, ct) ?? Task.CompletedTask;

        // Received messages stay locked for the rest of the run: a background loop renews them (and the session lock) every
        // LockSeconds/2 until the run ends. A lock reported lost is dropped, so a stale lock is never extended.
        private readonly CancellationTokenSource stopRenewals = new();
        private readonly List<Task> renewals = [];
        public void RenewLocks(string queue, List<string> lockTokens, string? sessionLock, TimeSpan interval)
        {
            if (lockTokens.Count == 0 && sessionLock is null) return;
            lock (renewals) renewals.Add(Task.Run(() => RenewLoopAsync(queue, lockTokens, sessionLock, interval, stopRenewals.Token)));
        }

        private async Task RenewLoopAsync(string queue, List<string> lockTokens, string? sessionLock, TimeSpan interval, CancellationToken ct)
        {
            try
            {
                while (lockTokens.Count > 0 || sessionLock is not null)
                {
                    await Task.Delay(interval, ct);
                    if (sessionLock is not null && !await RenewAsync("renewSessionLock", new JsonObject { ["queue"] = queue, ["sessionLock"] = sessionLock }, ct))
                        return; // The session moved on: its messages are no longer ours either.
                    foreach (var token in lockTokens.ToArray())
                        if (!await RenewAsync("renewLock", new JsonObject { ["queue"] = queue, ["lockToken"] = token }, ct)) lockTokens.Remove(token);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        /// <summary>False when the lock is lost; other failures (a transient database error) are retried at the next interval.</summary>
        private async Task<bool> RenewAsync(string operation, JsonObject request, CancellationToken ct)
        {
            try { await DbQueueAsync(context, operation, request, ct); return true; }
            catch (RunnerOperationException e) when (e.Code is "dbqueue_lock_lost" or "dbqueue_session_lock_lost")
            {
                try { await LogAsync("Warning", $"DbQueue lock renewal stopped: {e.Code}", ct); } catch (Exception) { } // logging never fails the run
                return false;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return true; }
        }

        public async Task StopRenewalsAsync()
        {
            await stopRenewals.CancelAsync();
            Task[] running; lock (renewals) running = [.. renewals];
            await Task.WhenAll(running);
            stopRenewals.Dispose();
        }
    }

    private static JsonObject Time(DateTime utc) => new() { ["resumeAt"] = utc.ToString("O", CultureInfo.InvariantCulture) };

    private async Task RunListAsync(IReadOnlyList<FlowAction> actions, FlowScope scope, string prefix, Run run, bool frozen, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            var path = prefix + action.Name;
            var checkpointed = Checkpointed.Contains(action.Type);
            if (checkpointed && run.TryReplay(path, out var replayed)) { scope.Set(action.Name, replayed); continue; }
            if (checkpointed && frozen) throw new FlowReplayEnd();
            JsonNode? output;
            try { output = await ExecuteWithRetryAsync(action, scope, path, run, frozen, ct); }
            catch (FlowValidationException e)
            {
                if (!frozen) await run.LogAsync("Error", $"Flow action '{path}' failed: {e.Message}", ct);
                throw new FlowStepFailed(new JobExecutionException("flow_expression_invalid"), action.Name);
            }
            catch (RunnerOperationException e)
            {
                if (!frozen && !e.Code.StartsWith("flow_fail_", StringComparison.Ordinal)) await run.LogAsync("Error", $"Flow action '{path}' failed: {e.Code}", ct);
                throw new FlowStepFailed(e, action.Name);
            }
            scope.Set(action.Name, output);
            if (checkpointed) await run.RecordAsync(path, output, ct);
        }
    }

    private async Task<JsonNode?> ExecuteWithRetryAsync(FlowAction action, FlowScope scope, string path, Run run, bool frozen, CancellationToken ct)
    {
        if (frozen || FlowRetry.Of(action) is not { } retry) return await ExecuteAsync(action, scope, path, run, frozen, ct);
        string Key(int n) => $"{path}#retry{run.Epoch}.{n}";
        var used = 0;
        while (used < retry.Count && run.LoadTime(Key(used + 1)) is not null) used++;
        if (used > 0) await PauseAsync(run.LoadTime(Key(used))!.Value);
        while (true)
        {
            try { return await ExecuteAsync(action, scope, path, run, frozen, ct); }
            catch (RunnerOperationException e) when (used < retry.Count)
            {
                var resumeAt = run.Now.AddSeconds(retry.Seconds(++used) * (0.9 + Random.Shared.NextDouble() * 0.2));
                await run.SaveAsync(Key(used), Time(resumeAt), ct);
                await run.LogAsync("Warning", $"Flow action '{path}' failed: {e.Code}. Retry {used} of {retry.Count} at {resumeAt:HH:mm:ss} UTC", ct);
                await PauseAsync(resumeAt);
            }
        }

        async Task PauseAsync(DateTime resumeAt)
        {
            var remaining = resumeAt - run.Now;
            if (remaining <= TimeSpan.Zero) return;
            if (retry.Seconds(used) > FlowRetry.InProcessSeconds) throw new FlowSuspended(resumeAt, path);
            await Task.Delay(remaining, ct);
        }
    }

    /// <summary>Runs a list that may fail and returns the failure. A recorded failure is not run again: the list replays frozen.</summary>
    private async Task<FlowStepFailed?> RunGuardedAsync(IReadOnlyList<FlowAction> actions, FlowScope scope, string prefix, string key, JsonObject? recorded, Run run, bool frozen, CancellationToken ct)
    {
        recorded ??= run.Load(key);
        try { await RunListAsync(actions, scope, prefix, run, frozen || recorded is not null, ct); }
        catch (FlowStepFailed e)
        {
            if (recorded is null && !frozen) await run.SaveAsync(key, e.Describe(), ct);
            if (recorded is null) return e;
        }
        catch (FlowReplayEnd) when (recorded is not null) { }
        return recorded is null ? null : new FlowStepFailed(new JobExecutionException(recorded["code"]!.GetValue<string>()), recorded["action"]!.GetValue<string>());
    }

    private async Task<JsonNode?> ScopeAsync(FlowAction action, FlowScope scope, string path, Run run, bool frozen, CancellationToken ct)
    {
        // "Handled" outlives the attempt: once catch has completed, a later attempt must not run the body again.
        var handled = run.Load(path + "#handled");
        var failure = await RunGuardedAsync(action.Actions, scope, path + ".body.", $"{path}#error{run.Epoch}", handled, run, frozen, ct);
        var error = failure?.Describe();
        if (failure is not null && action.Branch("catch") is { Count: > 0 } handler)
        {
            failure = await RunGuardedAsync(handler, scope.WithError(error!), path + ".catch.", $"{path}#catch{run.Epoch}", null, run, frozen, ct);
            if (failure is null && handled is null && !frozen) await run.SaveAsync(path + "#handled", (JsonObject)error!.DeepClone(), ct);
        }
        await RunListAsync(action.Branch("finally"), scope, path + ".finally.", run, frozen, ct);
        if (failure is not null) throw failure;
        return new JsonObject { ["status"] = error is null ? "Succeeded" : "Failed", ["error"] = error };
    }

    private async Task<JsonNode?> ParallelAsync(FlowAction action, FlowScope scope, string path, Run run, bool frozen, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outcome = new BranchOutcome();
        await Task.WhenAll(action.Branches.Select(async branch =>
        {
            try { await RunListAsync(branch.Actions, scope, $"{path}.{branch.Key}.", run, frozen, stop.Token); }
            catch (Exception e) when (outcome.Pause(e)) { }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { } // stopped by a sibling's failure, or by ct below
            catch (Exception e) { outcome.Fail(e); await stop.CancelAsync(); }
        }));
        ct.ThrowIfCancellationRequested();
        outcome.ThrowIfAny();
        return new JsonObject { ["branches"] = action.Branches.Count };
    }

    /// <summary>What concurrent branches ended with: a failure wins, then the end of a frozen replay, then the earliest resume time.</summary>
    private sealed class BranchOutcome
    {
        private readonly Lock gate = new();
        private Exception? failure;
        private FlowReplayEnd? end;
        private FlowSuspended? suspended;
        public bool Pause(Exception e)
        {
            lock (gate)
            {
                if (e is FlowReplayEnd x) { end = x; return true; }
                if (e is not FlowSuspended s) return false;
                if (suspended is null || s.ResumeAt < suspended.ResumeAt) suspended = s;
                return true;
            }
        }
        public void Fail(Exception e) { lock (gate) failure ??= e; }
        public void ThrowIfAny() { if ((failure ?? end ?? (Exception?)suspended) is { } e) ExceptionDispatchInfo.Throw(e); }
    }

    private async Task<JsonNode?> WaitAsync(FlowAction action, string path, Run run, CancellationToken ct)
    {
        if (signals is null) throw new JobExecutionException("flow_signals_unavailable");
        var names = FlowParser.SignalNames(action);
        var key = path + FlowSignals.WaitSuffix;
        if (run.LoadTime(key) is not { } deadline)
        {
            deadline = run.Now.AddSeconds(action.Settings["timeoutSeconds"]?.GetValue<int>() ?? 7 * 86400);
            var record = Time(deadline); record["signals"] = new JsonArray([.. names.Select(x => (JsonNode?)x)]);
            await run.SaveAsync(key, record, ct);
        }
        // Read after the wait is recorded: a signal sent from now on finds it (or the running job) and wakes the run.
        if (await signals.FindAsync(run.Context.JobId, names, ct) is { } signal)
            return new JsonObject { ["signal"] = signal.Name, ["payload"] = JsonNode.Parse(signal.PayloadJson), ["by"] = signal.By, ["timedOut"] = false };
        if (run.Now < deadline) throw new FlowSuspended(deadline, path);
        if (action.Settings["onTimeout"]?.GetValue<string>() != "continue") throw new JobExecutionException("flow_wait_timeout");
        return new JsonObject { ["signal"] = null, ["payload"] = null, ["by"] = null, ["timedOut"] = true };
    }

    private async Task<JsonNode?> ChildAsync(FlowAction action, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        if (launcher is null) throw new JobExecutionException("flow_child_unavailable");
        var key = path + "#child";
        if (!Guid.TryParse(run.Load(key)?["jobId"]?.GetValue<string>(), out var childId))
        {
            if (run.Depth + 1 > MaxChildDepth) throw new JobExecutionException("flow_child_depth");
            var settings = action.Settings;
            var launched = await launcher.EnqueueAsync(settings["flow"]!.GetValue<string>(), settings["version"]!.GetValue<int>(), FlowTemplate.Evaluate(settings["input"], scope) as JsonObject,
                FlowLauncher.ChildKey(run.Context.JobId, path), new FlowParent(run.Context.JobId, path, run.Depth + 1), settings["maxAttempts"]?.GetValue<int>() ?? 3, ct);
            if (launched.Job is null) { await run.LogAsync("Error", $"Child flow of '{path}' was not started: {launched.Error}", ct); throw new JobExecutionException("flow_child_rejected"); }
            childId = launched.Job.Id;
            await run.SaveAsync(key, new JsonObject { ["jobId"] = childId.ToString() }, ct);
            await run.LogAsync("Information", $"Flow action '{path}' started child job {childId}", ct);
        }
        var child = await launcher.FindAsync(childId, ct) ?? throw new JobExecutionException("flow_child_missing");
        switch (child.State)
        {
            case JobState.Succeeded:
                var output = (child.ResultJson is null ? null : JsonNode.Parse(child.ResultJson) as JsonObject) ?? [];
                output["jobId"] = childId.ToString();
                return output;
            case JobState.DeadLetter or JobState.Cancelled:
                await run.LogAsync("Error", $"Child job {childId} of '{path}' ended as {child.State}", ct);
                throw new JobExecutionException("flow_child_failed");
            // The child's completion wakes this job. The poll covers endings that skip completion, such as cancellation.
            default: throw new FlowSuspended(run.Now + ChildPoll, path);
        }
    }

    private static async Task<JsonNode?> DelayAsync(JsonObject s, FlowScope scope, string path, Run run, bool frozen, CancellationToken ct)
    {
        if (run.LoadTime(path) is not { } resumeAt)
        {
            if (frozen) throw new FlowReplayEnd();
            var now = run.Now;
            if (s["seconds"] is { } seconds) resumeAt = now.AddSeconds(seconds.GetValue<int>());
            else if (DateTimeOffset.TryParse(FlowTemplate.Render(s["until"]!.GetValue<string>(), scope), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until)) resumeAt = until.UtcDateTime;
            else throw new JobExecutionException("flow_delay_invalid");
            if (resumeAt > now.AddSeconds(FlowParser.MaxDelaySeconds)) throw new JobExecutionException("flow_delay_too_long");
            resumeAt = new DateTime(resumeAt.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
            await run.SaveAsync(path, Time(resumeAt), ct);
        }
        if (run.Now < resumeAt) throw frozen ? new FlowReplayEnd() : new FlowSuspended(resumeAt, path);
        return new JsonObject { ["resumedAt"] = resumeAt.ToString("O", CultureInfo.InvariantCulture) };
    }

    private async Task<JsonNode?> ExecuteAsync(FlowAction action, FlowScope scope, string path, Run run, bool frozen, CancellationToken ct)
    {
        var s = action.Settings;
        string Text(string key, string fallback = "") => s[key]?.GetValue<string>() ?? fallback;
        switch (action.Type)
        {
            case "compose":
                return FlowTemplate.Evaluate(s["value"], scope);
            case "delay": return await DelayAsync(s, scope, path, run, frozen, ct);
            case "scope": return await ScopeAsync(action, scope, path, run, frozen, ct);
            case "parallel": return await ParallelAsync(action, scope, path, run, frozen, ct);
            case "wait": return await WaitAsync(action, path, run, ct);
            case "flow": return await ChildAsync(action, scope, path, run, ct);
            case "variable":
                return scope.WriteVariable(Text("op"), Text("variable"), s.ContainsKey("value") ? FlowTemplate.Evaluate(s["value"], scope) : null);
            case "switch":
            {
                var on = FlowTemplate.Evaluate(s["on"], scope);
                var cases = s["cases"]!.AsArray();
                var match = Enumerable.Range(0, cases.Count).Cast<int?>().FirstOrDefault(i => FlowTemplate.Compare("equals", on, FlowTemplate.Evaluate(cases[i!.Value]!["value"], scope)));
                var key = match is { } index ? $"case{index}" : "default";
                await RunListAsync(action.Branch(key), scope, $"{path}.{key}.", run, frozen, ct);
                return new JsonObject { ["matched"] = match is null ? null : cases[match.Value]!["value"]?.DeepClone(), ["default"] = match is null };
            }
            case "fail":
                if (!frozen) await run.LogAsync("Error", $"Flow failed at '{path}' with code {Text("code")}", ct);
                throw new JobExecutionException("flow_fail_" + Text("code"));
            case "condition":
            {
                var test = (JsonObject)s["if"]!;
                var result = FlowTemplate.Compare(test["op"]!.GetValue<string>(), FlowTemplate.Evaluate(test["left"], scope), FlowTemplate.Evaluate(test["right"], scope));
                await RunListAsync(result ? action.Actions : action.Else, scope, path + (result ? ".then." : ".else."), run, frozen, ct);
                return new JsonObject { ["result"] = result };
            }
            case "foreach":
            {
                if (FlowTemplate.EvaluateString(Text("items"), scope) is not JsonArray items) throw new JobExecutionException("flow_foreach_items_not_array");
                if (items.Count > MaxForeachItems) throw new JobExecutionException("flow_foreach_too_many_items");
                var concurrency = s["concurrency"]?.GetValue<int>() ?? 1;
                var snapshot = items.Select(x => x?.DeepClone()).ToArray();
                // With concurrency, an item that waits frees its place and the others go on; the run then resumes at the earliest time.
                var outcome = new BranchOutcome();
                await Parallel.ForEachAsync(Enumerable.Range(0, snapshot.Length), new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (index, token) =>
                {
                    try { await RunListAsync(action.Actions, scope.Child(snapshot[index], index), $"{path}[{index}].", run, frozen, token); }
                    catch (Exception e) when (concurrency > 1 && outcome.Pause(e)) { }
                });
                outcome.ThrowIfAny();
                return new JsonObject { ["count"] = snapshot.Length };
            }
            case "http":
            {
                var query = s["query"] is JsonObject q ? q.ToDictionary(x => x.Key, x => FlowTemplate.Format(FlowTemplate.Evaluate(x.Value, scope)), StringComparer.Ordinal)
                    : new Dictionary<string, string>();
                var call = new HttpCall(Text("connection"), Text("method", "GET"), FlowTemplate.Render(Text("path"), scope, Uri.EscapeDataString), query,
                    s["body"] is null ? null : FlowTemplate.Evaluate(s["body"], scope));
                var response = await connectors.SendHttpAsync(call, ct);
                var status = response["status"]!.GetValue<int>();
                var failOnStatus = s["failOnStatus"]?.GetValueKind() != JsonValueKind.False;
                if (failOnStatus && status is < 200 or > 299) throw new JobExecutionException($"http_status_{status}");
                return response;
            }
            case "database":
            {
                var parameters = FlowTemplate.Evaluate(s["parameters"] ?? new JsonObject(), scope)!;
                var types = s["parameterTypes"] is JsonObject t ? t.ToDictionary(x => x.Key, x => x.Value!.GetValue<string>(), StringComparer.Ordinal) : null;
                var request = new DatabaseRequest(Text("connection"), Text("commandText"), JsonSerializer.SerializeToElement(parameters), Text("mode", "execute"),
                    s["timeoutSeconds"]?.GetValue<int>() ?? 30, s["maxRows"]?.GetValue<int>() ?? 100, types);
                var result = await database.RunAsync(request, ct);
                return JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
            }
            case "mail":
            {
                var html = s["html"]?.GetValueKind() == JsonValueKind.True;
                string[] Recipients(string key) => s[key] is JsonArray list ? list.Select(x => FlowTemplate.Format(FlowTemplate.Evaluate(x, scope))).ToArray() : [];
                var request = new MailMessageRequest(Text("connection"), Recipients("to"), Recipients("cc"), FlowTemplate.Render(Text("subject"), scope),
                    FlowTemplate.Render(Text("body"), scope, html ? System.Net.WebUtility.HtmlEncode : null), html, $"{scope.RunId}:{path}");
                await connectors.SendMailAsync(request, ct);
                return new JsonObject { ["sent"] = true, ["recipients"] = request.To.Count + request.Cc.Count };
            }
            case "dbqueue":
            {
                // Sends are staged again by every replay. Inside a frozen replay only a send that really ran may be staged.
                var sends = Text("operation") == "send" && run.MarksSends;
                if (sends && frozen && run.Load(path + "#sent") is null) throw new FlowReplayEnd();
                JsonNode? result;
                try { result = await QueueAsync(s, scope, path, run, ct); }
                catch (RunnerOperationException e) when (frozen) { throw new FlowReplayFailed(e); }
                if (sends && !frozen) await run.SaveAsync(path + "#sent", new JsonObject(), ct);
                return result;
            }
            default: throw new JobExecutionException("flow_unknown_action");
        }
    }

    /// <summary>
    /// DbQueue through the generic host call (Flows does not reference the module). Sends are an outbox and dead-letters
    /// apply on success; a retried attempt receives again because a failed attempt's locks are released.
    /// </summary>
    private static async Task<JsonNode?> QueueAsync(JsonObject s, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        var queue = s["queue"]!.GetValue<string>();
        string? Templated(string key) => s[key] is null ? null : FlowTemplate.Render(s[key]!.GetValue<string>(), scope);
        switch (s["operation"]!.GetValue<string>())
        {
            case "send":
            {
                var body = FlowTemplate.Evaluate(s["body"], scope);
                var request = new JsonObject
                {
                    ["queue"] = queue,
                    ["body"] = body is JsonValue text && text.GetValueKind() == JsonValueKind.String ? text.GetValue<string>() : body?.ToJsonString() ?? "null",
                    // Stable across replays, so a value read from this step before a suspend stays true after it.
                    ["messageId"] = Templated("messageId") is { Length: > 0 } id ? id : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope.RunId}:{path}")))[..32], ["correlationId"] = Templated("correlationId"), ["sessionId"] = Templated("sessionId"),
                    ["properties"] = s["properties"] is JsonObject p ? new JsonObject(p.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)FlowTemplate.Format(FlowTemplate.Evaluate(x.Value, scope))))) : null,
                    ["delaySeconds"] = s["delaySeconds"]?.GetValue<int>()
                };
                return await DbQueueAsync(run.Context, "send", request, ct);
            }
            case "receive":
            {
                run.GoLive();
                var max = s["maxMessages"]?.GetValue<int>() ?? 1;
                var wait = s["maxWaitSeconds"]?.GetValue<int>() ?? 0;
                var sessionId = Templated("sessionId");
                string? sessionLock = null;
                int? sessionLockSeconds = null;
                JsonNode? response = null;
                if (sessionId is null)
                {
                    try { response = await DbQueueAsync(run.Context, "receive", new JsonObject { ["queue"] = queue, ["maxMessages"] = max, ["maxWaitSeconds"] = wait }, ct); }
                    catch (RunnerOperationException e) when (e.Code == "dbqueue_session_required") { }
                }
                if (response is null)
                {
                    // Session queue: lock the named session, or the next free one, waiting up to maxWaitSeconds for one to be free.
                    var deadline = DateTime.UtcNow.AddSeconds(wait);
                    JsonNode? accepted;
                    while ((accepted = (await DbQueueAsync(run.Context, "acceptSession", new JsonObject { ["queue"] = queue, ["sessionId"] = sessionId }, ct))?["session"]) is not JsonObject)
                    {
                        var remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero) return new JsonObject { ["messages"] = new JsonArray(), ["sessionId"] = null };
                        await Task.Delay(remaining < TimeSpan.FromMilliseconds(500) ? remaining : TimeSpan.FromMilliseconds(500), ct);
                    }
                    var session = (JsonObject)accepted;
                    sessionId = session["sessionId"]!.GetValue<string>();
                    sessionLock = session["sessionLock"]!.GetValue<string>();
                    sessionLockSeconds = session["lockSeconds"]?.GetValue<int>();
                    response = await DbQueueAsync(run.Context, "receive", new JsonObject { ["queue"] = queue, ["maxMessages"] = max, ["maxWaitSeconds"] = wait, ["sessionLock"] = sessionLock }, ct);
                }
                var messages = response!["messages"]!.AsArray();
                // Record "complete" now, while the lock is fresh: the completion transaction applies it only if the whole run
                // succeeds (a failed run returns the messages), and a later deadletter step replaces it. Locks are renewed every
                // LockSeconds/2 while the run lasts; if one is lost anyway, the message may be redelivered (at least once).
                foreach (var message in messages)
                    await DbQueueAsync(run.Context, "complete", new JsonObject { ["queue"] = queue, ["lockToken"] = message!["lockToken"]!.GetValue<string>() }, ct);
                // The lock duration comes from the server, so renewal never depends on this host's clock agreeing with the database's.
                // An empty session receive still holds the session lock, so the session's duration applies too.
                var lockSeconds = messages.Select(m => m?["lockSeconds"]?.GetValue<int>()).Append(sessionLockSeconds).Where(x => x > 0).Min() ?? 60;
                run.RenewLocks(queue, [.. messages.Select(m => m!["lockToken"]!.GetValue<string>())], sessionLock,
                    TimeSpan.FromTicks(Math.Clamp(TimeSpan.FromSeconds(lockSeconds).Ticks / 2, TimeSpan.FromSeconds(1).Ticks, TimeSpan.FromMinutes(30).Ticks)));
                return new JsonObject { ["messages"] = messages.DeepClone(), ["sessionId"] = sessionLock is null ? null : sessionId };
            }
            default:
            {
                var lockToken = Templated("lockToken")!;
                await DbQueueAsync(run.Context, "deadletter", new JsonObject { ["queue"] = queue, ["lockToken"] = lockToken, ["reason"] = Templated("reason") ?? "flow" }, ct);
                return new JsonObject { ["deadLettered"] = true };
            }
        }
    }

    private static async Task<JsonNode?> DbQueueAsync(JobContext context, string operation, JsonObject request, CancellationToken ct)
    {
        var invoke = context.InvokeHostAsync ?? throw new JobExecutionException("dbqueue_unavailable");
        return JsonNode.Parse(await invoke("dbqueue." + operation, request.ToJsonString(), ct));
    }
}

/// <param name="Parent">Set by Runner for a child flow; submissions that carry it are refused.</param>
public sealed record FlowRunRequest(string Flow, int Version, JsonElement Input = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FlowParent? Parent = null);
public sealed record FlowParent(Guid JobId, string Path, int Depth);

public sealed class FlowJobHandler(IDbContextFactory<RunnerDb> factory, FlowRunner runner) : IJobHandler
{
    public const string JobType = "runner.flow";
    public string Type => JobType;

    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<FlowRunRequest>(context.Payload, JsonSerializerOptions.Web) ?? throw new JobExecutionException("invalid_flow_request");
        await using var db = await factory.CreateDbContextAsync(ct);
        var record = await db.Set<FlowRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == request.Flow && x.Version == request.Version, ct)
            ?? throw new JobExecutionException("flow_not_found");
        if (!record.Enabled) throw new JobExecutionException("flow_disabled");
        var document = FlowParser.Parse(record.DefinitionJson);
        var input = request.Input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : JsonNode.Parse(request.Input.GetRawText());
        var result = await runner.RunAsync(document, input, context, ct, request.Parent?.Depth ?? 0);
        var json = result.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new JobExecutionException("flow_output_too_large");
        context.ReportResult?.Invoke(json);
    }
}
