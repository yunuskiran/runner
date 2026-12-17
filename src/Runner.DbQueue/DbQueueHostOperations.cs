using System.Text.Json;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>
/// The <c>dbqueue.*</c> host operations behind Runner.DbQueue.Abstractions. Every call is fenced by the calling attempt's
/// lease in the store it reaches; requests and responses are camelCase JSON.
/// </summary>
public static class DbQueueHostOperations
{
    // Responses are parsed by JSON readers (never rendered as HTML), so only JSON-required characters are escaped; this keeps
    // a received body close to its stored size within the host-call payload limit.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static readonly IReadOnlyList<string> Names = ["dbqueue.send", "dbqueue.receive", "dbqueue.complete", "dbqueue.abandon", "dbqueue.deadletter",
        "dbqueue.renewLock", "dbqueue.acceptSession", "dbqueue.getSessionState", "dbqueue.setSessionState", "dbqueue.renewSessionLock"];

    private sealed record SendDto(string Queue, string Body, string? MessageId, string? CorrelationId, string? SessionId,
        Dictionary<string, string>? Properties, int? DelaySeconds, int? TtlSeconds);
    private sealed record ReceiveDto(string Queue, int MaxMessages, double MaxWaitSeconds, string? SessionLock);
    private sealed record LockDto(string Queue, string LockToken, string? Reason);
    private sealed record SessionDto(string Queue, string? SessionId, string? SessionLock, string? State);

    public static IReadOnlyList<IHostOperation> Create(DbQueueStore store, DbQueueReceiver receiver, DbQueueSessions sessions) =>
    [
        Op<SendDto>("send", async (call, r, ct) => new
        {
            messageId = await store.SendAsync(call, new SendRequest(r.Queue, r.Body, r.MessageId, r.CorrelationId, r.SessionId, r.Properties, r.DelaySeconds, r.TtlSeconds), ct)
        }),
        Op<ReceiveDto>("receive", async (call, r, ct) =>
        {
            if (double.IsNaN(r.MaxWaitSeconds) || r.MaxWaitSeconds < 0) throw DbQueueLimits.Error("dbqueue_invalid_request");
            var wait = TimeSpan.FromSeconds(Math.Min(r.MaxWaitSeconds, DbQueueReceiver.MaxWait.TotalSeconds));
            var messages = await receiver.ReceiveAsync(call, r.Queue, r.MaxMessages, wait, r.SessionLock, ct);
            return new { messages };
        }),
        Op<LockDto>("complete", async (call, r, ct) => { await receiver.CompleteAsync(call, r.Queue, r.LockToken, ct); return new { }; }),
        Op<LockDto>("abandon", async (call, r, ct) => { await receiver.AbandonAsync(call, r.Queue, r.LockToken, ct); return new { }; }),
        Op<LockDto>("deadletter", async (call, r, ct) => { await receiver.DeadLetterAsync(call, r.Queue, r.LockToken, r.Reason ?? "", ct); return new { }; }),
        Op<LockDto>("renewLock", async (call, r, ct) => new { lockedUntilUtc = await receiver.RenewLockAsync(call, r.Queue, r.LockToken, ct) }),
        Op<SessionDto>("acceptSession", async (call, r, ct) => new { session = await sessions.AcceptAsync(call, r.Queue, r.SessionId, ct) }),
        Op<SessionDto>("getSessionState", async (call, r, ct) => new { state = await sessions.GetStateAsync(call, r.Queue, Lock(r), ct) }),
        Op<SessionDto>("setSessionState", async (call, r, ct) => { await sessions.SetStateAsync(call, r.Queue, Lock(r), r.State, ct); return new { }; }),
        Op<SessionDto>("renewSessionLock", async (call, r, ct) => new { lockedUntilUtc = await sessions.RenewLockAsync(call, r.Queue, Lock(r), ct) })
    ];

    private static string Lock(SessionDto r) => r.SessionLock ?? throw DbQueueLimits.Error("dbqueue_invalid_request");

    private static HostOperation<T> Op<T>(string name, Func<HostCall, T, CancellationToken, Task<object>> handler) => new("dbqueue." + name, handler);

    private sealed class HostOperation<T>(string name, Func<HostCall, T, CancellationToken, Task<object>> handler) : IHostOperation
    {
        public string Name => name;

        public async Task<string> InvokeAsync(HostCall call, string payload, CancellationToken ct)
        {
            T request;
            try { request = JsonSerializer.Deserialize<T>(payload, Json) ?? throw DbQueueLimits.Error("dbqueue_invalid_request"); }
            catch (JsonException) { throw DbQueueLimits.Error("dbqueue_invalid_request"); }
            // Required strings are non-nullable in the records but JSON may omit them.
            if (request is SendDto { Queue: null } or SendDto { Body: null } or ReceiveDto { Queue: null } or LockDto { Queue: null } or LockDto { LockToken: null } or SessionDto { Queue: null })
                throw DbQueueLimits.Error("dbqueue_invalid_request");
            return JsonSerializer.Serialize(await handler(call, request, ct), Json);
        }
    }
}
