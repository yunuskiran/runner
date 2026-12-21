using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>
/// Interprets a flow inside one job attempt. Side-effecting leaf actions (http, database, mail), waits and child flows are checkpointed
/// with lease-fenced writes, so a retried attempt replays their recorded outputs instead of repeating them. Containers
/// (condition, foreach) and compose are recomputed deterministically from those outputs. Delivery to external systems
/// remains at least once: a crash between a side effect and its checkpoint repeats that one action.
/// </summary>
public sealed class FlowRunner(FlowConnectors connectors, DatabaseCommands database, ClusterClock? clusterClock = null, FlowRunStore? store = null)
{
    /// <summary>Current UTC time for suspend points; the sampled cluster clock in the host.</summary>
    public Func<DateTime> Clock { get; init; } = () => clusterClock?.UtcNow ?? DateTime.UtcNow;
    /// <summary>In-process wait for short retry back-offs (at most <see cref="FlowParser.MaxInProcessBackoffSeconds"/>).</summary>
    public Func<TimeSpan, CancellationToken, Task> Sleep { get; init; } = Task.Delay;
    public const int MaxForeachItems = 10000, MaxCheckpointBytes = 256 * 1024;
    private static readonly string[] Checkpointed = ["http", "database", "mail", "wait", "flow"];
    public const int MaxChildDepth = 5;
    /// <summary>How often a waiting parent looks at its child when no completion woke it.</summary>
    public static readonly TimeSpan ChildCheckInterval = TimeSpan.FromMinutes(5);

    public async Task<JsonObject> RunAsync(FlowDocument flow, JsonNode? input, JobContext context, CancellationToken ct, int depth = 0)
    {
        IReadOnlyDictionary<string, string> saved = flow.Checkpoints && context.LoadCheckpointsAsync is { } load
            ? await load(ct) : new Dictionary<string, string>();
        var run = new Run(flow.Checkpoints ? context.SaveCheckpointAsync : null, saved, context) { Depth = depth };
        try { await RunListAsync(flow.Actions, new FlowScope(input, context.JobId), "", run, ct); }
        catch (FlowSuspended suspended) { throw new JobSuspendedException(suspended.ResumeAt, suspended.Path); }
        finally { await run.StopRenewalsAsync(); }
        return new JsonObject { ["status"] = "Succeeded", ["executedActions"] = run.Executed, ["replayedActions"] = run.Replayed };
    }

    private sealed class Run(Func<string, string, CancellationToken, Task>? save, IReadOnlyDictionary<string, string> saved, JobContext context)
    {
        private int executed, replayed;
        // A retry may receive different messages, so once a receive ran, checkpoints recorded by an earlier attempt no
        // longer describe this attempt's work: later steps run live and are not recorded.
        private volatile bool live;
        public void GoLive() => live = true;
        public JobContext Context => context;
        /// <summary>0 for a run started directly, 1 for its child and so on.</summary>
        public int Depth { get; init; }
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
            if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxCheckpointBytes) throw new JobExecutionException("flow_output_too_large");
            await save(path, json, ct);
        }
        public bool CanRecord => save is not null && !live;
        /// <summary>The raw checkpoint a suspend point recorded in an earlier attempt, if any.</summary>
        public JsonNode? Pending(string path) => saved.TryGetValue(path, out var json) ? JsonNode.Parse(json) : null;
        public async Task SavePendingAsync(string path, JsonNode value, CancellationToken ct)
        {
            if (save is null) throw new JobExecutionException("flow_checkpoints_required");
            await save(path, value.ToJsonString(), ct);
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

    private async Task RunListAsync(IReadOnlyList<FlowAction> actions, FlowScope scope, string prefix, Run run, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            var path = prefix + action.Name;
            if (Checkpointed.Contains(action.Type) && run.TryReplay(path, out var replayed)) { scope.Set(action.Name, replayed); continue; }
            JsonNode? output;
            try { output = action.Settings["retry"] is JsonObject retry ? await RetryAsync(action, retry, scope, path, run, ct) : await ExecuteAsync(action, scope, path, run, ct); }
            catch (FlowValidationException e)
            {
                await run.LogAsync("Error", $"Flow action '{path}' failed: {e.Message}", ct);
                throw new JobExecutionException("flow_expression_invalid");
            }
            catch (JobExecutionException e) when (!e.Code.StartsWith("flow_", StringComparison.Ordinal))
            {
                e.Data[FailedPath] ??= path;
                await run.LogAsync("Error", $"Flow action '{path}' failed: {e.Code}", ct);
                throw;
            }
            catch (Exception e) when (e is JobExecutionException or RunnerOperationException) { e.Data[FailedPath] ??= path; throw; }
            scope.Set(action.Name, output);
            if (Checkpointed.Contains(action.Type)) await run.RecordAsync(path, output, ct);
        }
    }

    private async Task<JsonNode?> ExecuteAsync(FlowAction action, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        var s = action.Settings;
        string Text(string key, string fallback = "") => s[key]?.GetValue<string>() ?? fallback;
        switch (action.Type)
        {
            case "compose":
                return FlowTemplate.Evaluate(s["value"], scope);
            case "fail":
                await run.LogAsync("Error", $"Flow failed at '{path}' with code {Text("code")}", ct);
                throw new JobExecutionException("flow_fail_" + Text("code"));
            case "condition":
            {
                var test = (JsonObject)s["if"]!;
                var result = FlowTemplate.Compare(test["op"]!.GetValue<string>(), FlowTemplate.Evaluate(test["left"], scope), FlowTemplate.Evaluate(test["right"], scope));
                await RunListAsync(result ? action.Actions : action.Else, scope, path + (result ? ".then." : ".else."), run, ct);
                return new JsonObject { ["result"] = result };
            }
            case "foreach":
            {
                if (FlowTemplate.EvaluateString(Text("items"), scope) is not JsonArray items) throw new JobExecutionException("flow_foreach_items_not_array");
                if (items.Count > MaxForeachItems) throw new JobExecutionException("flow_foreach_too_many_items");
                var concurrency = s["concurrency"]?.GetValue<int>() ?? 1;
                var snapshot = items.Select(x => x?.DeepClone()).ToArray();
                // Every item runs until it finishes or suspends; the step then suspends until the earliest resume time.
                var suspends = new System.Collections.Concurrent.ConcurrentBag<FlowSuspended>();
                await Parallel.ForEachAsync(Enumerable.Range(0, snapshot.Length), new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                    async (index, token) =>
                    {
                        try { await RunListAsync(action.Actions, scope.Child(snapshot[index], index), $"{path}[{index}].", run, token); }
                        catch (FlowSuspended suspended) { suspends.Add(suspended); }
                    });
                if (FlowSuspended.Earliest(suspends) is { } first) throw first;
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
                return await QueueAsync(s, scope, run, ct);
            case "delay":
                return await DelayAsync(s, scope, path, run, ct);
            case "wait":
                return await WaitAsync(s, path, run, ct);
            case "flow":
                return await ChildAsync(s, scope, path, run, ct);
            case "variable":
                return new JsonObject { ["value"] = scope.Variables.Apply(Text("op"), Text("variable"), s.ContainsKey("value") ? FlowTemplate.Evaluate(s["value"], scope) : null) };
            case "scope":
                return await ScopeAsync(action, scope, path, run, ct);
            case "switch":
            {
                var on = FlowTemplate.EvaluateString(Text("on"), scope);
                var match = action.Branches.FirstOrDefault(b => FlowTemplate.Compare("equals", on, b.Value));
                await RunListAsync(match?.Actions ?? action.Else, scope, $"{path}.{match?.Key ?? "default"}.", run, ct);
                return new JsonObject { ["case"] = match is null ? "default" : action.Branches.ToList().IndexOf(match).ToString(System.Globalization.CultureInfo.InvariantCulture) };
            }
            case "parallel":
                return await ParallelAsync(action, scope, path, run, ct);
            default: throw new JobExecutionException("flow_unknown_action");
        }
    }

    /// <summary>
    /// Retries a failed leaf step. Short back-offs wait in process; longer ones record <c>path#retryN</c> and suspend, so the
    /// resumed run knows how many retries were used. Only step failures are retried, never cancellation or flow errors.
    /// </summary>
    private async Task<JsonNode?> RetryAsync(FlowAction action, JsonObject retry, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        var count = retry["count"]!.GetValue<int>();
        var failures = 0;
        while (failures < count && run.Pending($"{path}#retry{failures + 1}") is { } pending)
        {
            failures++;
            var resumeAt = DateTime.SpecifyKind(pending["resumeAt"]!.GetValue<DateTime>(), DateTimeKind.Utc);
            if (failures == count || run.Pending($"{path}#retry{failures + 1}") is null)
                if (resumeAt > Clock()) throw new FlowSuspended(resumeAt, path);
        }
        while (true)
        {
            try { return await ExecuteAsync(action, scope, path, run, ct); }
            catch (Exception e) when (failures < count && e is JobExecutionException or RunnerOperationException && !Code(e).StartsWith("flow_", StringComparison.Ordinal))
            {
                failures++;
                var backoff = FlowParser.Backoff(retry, failures, Random.Shared.NextDouble());
                await run.LogAsync("Warning", $"Flow action '{path}' failed with {Code(e)}; retry {failures} of {count} in {backoff.TotalSeconds:0.#} s", ct);
                if (backoff.TotalSeconds <= FlowParser.MaxInProcessBackoffSeconds) { await Sleep(backoff, ct); continue; }
                var resumeAt = Clock() + backoff;
                await run.SavePendingAsync($"{path}#retry{failures}", new JsonObject { ["count"] = failures, ["resumeAt"] = resumeAt }, ct);
                throw new FlowSuspended(resumeAt, path);
            }
        }
        static string Code(Exception e) => e is JobExecutionException j ? j.Code : ((RunnerOperationException)e).Code;
    }

    private const string FailedPath = "flow.failedPath";

    /// <summary>
    /// try/catch/finally. The catch sees <c>actions.&lt;scope&gt;.error</c> ({code, action}). When the catch starts the error is
    /// recorded as <c>path#failed</c>, so a replay after a suspend inside the catch goes straight to the catch again.
    /// Suspends and cancellation are never caught, and finally does not run for them (the resumed run will).
    /// </summary>
    private async Task<JsonNode?> ScopeAsync(FlowAction action, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        JsonObject? error = run.Pending(path + "#failed") is JsonObject recorded ? recorded : null;
        Exception? failure = null;
        if (error is null)
        {
            try { await RunListAsync(action.Actions, scope, path + ".try.", run, ct); }
            catch (Exception e) when (e is JobExecutionException or RunnerOperationException && !ct.IsCancellationRequested)
            {
                failure = e;
                error = new JsonObject { ["code"] = e is JobExecutionException j ? j.Code : ((RunnerOperationException)e).Code, ["action"] = e.Data[FailedPath] as string ?? path };
                if (action.Else.Count > 0 && run.CanRecord) await run.SavePendingAsync(path + "#failed", error.DeepClone(), ct);
            }
        }
        var output = new JsonObject { ["status"] = error is null ? "Succeeded" : "Failed", ["error"] = error?.DeepClone() };
        scope.Set(action.Name, output);
        Exception? rethrow = action.Else.Count > 0 ? null : failure;
        if (error is not null && action.Else.Count > 0)
        {
            try { await RunListAsync(action.Else, scope, path + ".catch.", run, ct); }
            catch (Exception e) when (e is JobExecutionException or RunnerOperationException && !ct.IsCancellationRequested) { rethrow = e; }
        }
        if (action.Finally.Count > 0) await RunListAsync(action.Finally, scope, path + ".finally.", run, ct);
        if (rethrow is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(rethrow);
        return output;
    }

    /// <summary>
    /// Runs every branch at once. The first failure cancels the other branches and fails the step; otherwise, if a branch
    /// suspended, the step suspends until the earliest resume time once every branch finished or suspended.
    /// </summary>
    private async Task<JsonNode?> ParallelAsync(FlowAction action, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        using var siblings = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var suspends = new System.Collections.Concurrent.ConcurrentBag<FlowSuspended>();
        Exception? failure = null;
        await Task.WhenAll(action.Branches.Select(async branch =>
        {
            try { await RunListAsync(branch.Actions, scope, $"{path}.{branch.Key}.", run, siblings.Token); }
            catch (FlowSuspended suspended) { suspends.Add(suspended); }
            catch (OperationCanceledException) when (siblings.IsCancellationRequested && !ct.IsCancellationRequested) { }
            catch (Exception e) { if (Interlocked.CompareExchange(ref failure, e, null) is null) await siblings.CancelAsync(); }
        }));
        ct.ThrowIfCancellationRequested();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        if (FlowSuspended.Earliest(suspends) is { } first) throw first;
        return new JsonObject { ["branches"] = action.Branches.Count };
    }

    /// <summary>
    /// A durable delay. The first time it is reached the resume time is recorded as a checkpoint and the run suspends;
    /// on every later replay the recorded time decides, so an early wake suspends again until the same time.
    /// </summary>
    private async Task<JsonNode?> DelayAsync(JsonObject s, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        var now = Clock();
        DateTime resumeAt;
        if (run.Pending(path)?["resumeAt"]?.GetValue<DateTime>() is { } recorded) resumeAt = DateTime.SpecifyKind(recorded, DateTimeKind.Utc);
        else
        {
            if (s["seconds"] is JsonValue seconds) resumeAt = now.AddSeconds(seconds.GetValue<int>());
            else
            {
                var value = FlowTemplate.EvaluateString(s["until"]!.GetValue<string>(), scope);
                if (value is not JsonValue text || text.GetValueKind() != JsonValueKind.String ||
                    !DateTime.TryParse(text.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var until))
                    throw new JobExecutionException("flow_delay_invalid_time");
                if (until > now.AddSeconds(FlowParser.MaxDelaySeconds)) throw new JobExecutionException("flow_delay_too_long");
                resumeAt = DateTime.SpecifyKind(until, DateTimeKind.Utc);
            }
            if (resumeAt > now) await run.SavePendingAsync(path, new JsonObject { ["resumeAt"] = resumeAt }, ct);
        }
        if (resumeAt > now) throw new FlowSuspended(resumeAt, path);
        return new JsonObject { ["resumedAt"] = resumeAt };
    }

    /// <summary>
    /// Waits for a signal. The deadline is recorded as <c>path#wait</c>, then the run suspends until it; the signal wakes the job.
    /// The outcome (signal or timeout) is recorded as the step output, so a late signal cannot change a replay.
    /// </summary>
    private async Task<JsonNode?> WaitAsync(JsonObject s, string path, Run run, CancellationToken ct)
    {
        var signals = store ?? throw new JobExecutionException("flow_wait_unavailable");
        var name = s["signal"]!.GetValue<string>();
        if (await signals.FindSignalAsync(run.Context.JobId, name, ct) is { } received) return received;
        var now = Clock();
        DateTime deadline;
        if (run.Pending(path + FlowRunStore.WaitSuffix)?["resumeAt"]?.GetValue<DateTime>() is { } recorded) deadline = DateTime.SpecifyKind(recorded, DateTimeKind.Utc);
        else
        {
            deadline = now.AddSeconds(s["timeoutSeconds"]!.GetValue<int>());
            await run.SavePendingAsync(path + FlowRunStore.WaitSuffix, new JsonObject { ["signal"] = name, ["resumeAt"] = deadline }, ct);
        }
        if (deadline > now) throw new FlowSuspended(deadline, path);
        if (s["onTimeout"]?.GetValue<string>() == "continue") return new JsonObject { ["timedOut"] = true };
        throw new JobExecutionException("flow_wait_timeout");
    }

    /// <summary>
    /// Runs a pinned child flow as its own job and suspends until it ends. The child is found again by its idempotency key,
    /// so a crash between enqueue and checkpoint does not start a second one.
    /// </summary>
    private async Task<JsonNode?> ChildAsync(JsonObject s, FlowScope scope, string path, Run run, CancellationToken ct)
    {
        var children = store ?? throw new JobExecutionException("flow_child_unavailable");
        if (run.Depth >= MaxChildDepth) throw new JobExecutionException("flow_child_depth");
        Guid childId;
        if (run.Pending(path + FlowRunStore.WaitSuffix)?["childId"]?.GetValue<Guid>() is { } recorded) childId = recorded;
        else
        {
            var input = s["input"] is null ? null : FlowTemplate.Evaluate(s["input"], scope);
            var launch = await children.StartChildAsync(s["flow"]!.GetValue<string>(), s["version"]!.GetValue<int>(), input,
                new FlowParent(run.Context.JobId, path, run.Depth + 1), Clock(), ct);
            if (launch.Job is null)
            {
                await run.LogAsync("Error", $"Flow action '{path}' could not start its child flow: {launch.Error}", ct);
                throw new JobExecutionException("flow_child_rejected");
            }
            childId = launch.Job.Id;
            await run.SavePendingAsync(path + FlowRunStore.WaitSuffix, new JsonObject
                { ["signal"] = FlowRunStore.ChildSignal(childId), ["resumeAt"] = Clock() + ChildCheckInterval, ["childId"] = childId }, ct);
            await run.LogAsync("Information", $"Flow action '{path}' started child run {childId}", ct);
        }
        var child = await children.ReadChildAsync(run.Context.JobId, childId, ct);
        if (child is { State: JobState.Succeeded }) return child.Value.ResultJson is { } json ? JsonNode.Parse(json) : new JsonObject();
        if (child is null or { State: JobState.DeadLetter or JobState.Cancelled })
        {
            await run.LogAsync("Error", $"Flow action '{path}': child run {childId} did not succeed", ct);
            throw new JobExecutionException("flow_child_failed");
        }
        throw new FlowSuspended(Clock() + ChildCheckInterval, path);
    }

    /// <summary>
    /// DbQueue through the generic host call (Flows does not reference the module). Sends are an outbox and dead-letters
    /// apply on success; a retried attempt receives again because a failed attempt's locks are released.
    /// </summary>
    private static async Task<JsonNode?> QueueAsync(JsonObject s, FlowScope scope, Run run, CancellationToken ct)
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
                    ["messageId"] = Templated("messageId"), ["correlationId"] = Templated("correlationId"), ["sessionId"] = Templated("sessionId"),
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

public sealed record FlowRunRequest(string Flow, int Version, JsonElement Input = default, FlowParent? Parent = null);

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
        context.ReportResult?.Invoke(result.ToJsonString());
    }
}

/// <summary>Unwinds a run to its suspend point; never caught by scope, catch or retry.</summary>
internal sealed class FlowSuspended(DateTime resumeAt, string path) : Exception($"Suspended at {path}")
{
    public DateTime ResumeAt { get; } = resumeAt;
    public string Path { get; } = path;
    public static FlowSuspended? Earliest(IEnumerable<FlowSuspended> suspends) => suspends.OrderBy(x => x.ResumeAt).ThenBy(x => x.Path, StringComparer.Ordinal).FirstOrDefault();
}
