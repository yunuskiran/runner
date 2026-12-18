using System.Text.Json;
using System.Text.Json.Serialization;
using Runner.Contracts;
namespace Runner.DbQueue.Abstractions;

/// <summary>Implements <see cref="IDbQueue"/> over the host's lease-fenced <see cref="JobContext.InvokeHostAsync"/> channel.</summary>
internal sealed class DbQueueClient(Func<string, string, CancellationToken, Task<string>> invoke) : IDbQueue
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal async Task<JsonElement> CallAsync(string operation, object request, CancellationToken ct)
    {
        var response = await invoke("dbqueue." + operation, JsonSerializer.Serialize(request, Json), ct);
        using var document = JsonDocument.Parse(response);
        return document.RootElement.Clone();
    }

    public async Task<string> SendAsync(string queue, string body, DbQueueSendOptions? options = null, CancellationToken ct = default)
    {
        var response = await CallAsync("send", new
        {
            queue, body, options?.MessageId, options?.CorrelationId, options?.SessionId, options?.Properties,
            delaySeconds = options?.Delay is { } delay ? (int?)Math.Ceiling(delay.TotalSeconds) : null,
            ttlSeconds = options?.TimeToLive is { } ttl ? (int?)Math.Ceiling(ttl.TotalSeconds) : null
        }, ct);
        return response.GetProperty("messageId").GetString()!;
    }

    public Task<IReadOnlyList<DbQueueMessage>> ReceiveAsync(string queue, int maxMessages = 1, TimeSpan? maxWait = null, CancellationToken ct = default) =>
        ReceiveCoreAsync(queue, maxMessages, maxWait, null, ct);

    internal async Task<IReadOnlyList<DbQueueMessage>> ReceiveCoreAsync(string queue, int maxMessages, TimeSpan? maxWait, string? sessionLock, CancellationToken ct)
    {
        var response = await CallAsync("receive", new { queue, maxMessages, maxWaitSeconds = maxWait?.TotalSeconds ?? 0, sessionLock }, ct);
        return response.GetProperty("messages").EnumerateArray().Select(m => new DbQueueMessage(queue, m.GetProperty("messageId").GetString()!,
            m.GetProperty("lockToken").GetString()!, m.GetProperty("sequenceNumber").GetInt64(), m.GetProperty("body").GetString()!,
            m.GetProperty("correlationId").GetString(), m.GetProperty("sessionId").GetString(),
            m.GetProperty("properties").Deserialize<Dictionary<string, string>>(Json)!, m.GetProperty("deliveryCount").GetInt32(),
            m.GetProperty("enqueuedUtc").GetDateTimeOffset(), m.GetProperty("lockedUntilUtc").GetDateTimeOffset())).ToList();
    }

    public Task CompleteAsync(DbQueueMessage message, CancellationToken ct = default) => CallAsync("complete", new { queue = message.Queue, lockToken = message.LockToken }, ct);
    public Task AbandonAsync(DbQueueMessage message, CancellationToken ct = default) => CallAsync("abandon", new { queue = message.Queue, lockToken = message.LockToken }, ct);
    public Task DeadLetterAsync(DbQueueMessage message, string reason, CancellationToken ct = default) =>
        CallAsync("deadletter", new { queue = message.Queue, lockToken = message.LockToken, reason }, ct);

    public async Task<DateTimeOffset> RenewLockAsync(DbQueueMessage message, CancellationToken ct = default) =>
        (await CallAsync("renewLock", new { queue = message.Queue, lockToken = message.LockToken }, ct)).GetProperty("lockedUntilUtc").GetDateTimeOffset();

    public async Task<IDbQueueSession?> AcceptSessionAsync(string queue, string? sessionId = null, CancellationToken ct = default)
    {
        var session = (await CallAsync("acceptSession", new { queue, sessionId }, ct)).GetProperty("session");
        return session.ValueKind == JsonValueKind.Null ? null
            : new DbQueueSessionClient(this, queue, session.GetProperty("sessionId").GetString()!, session.GetProperty("sessionLock").GetString()!);
    }
}

internal sealed class DbQueueSessionClient(DbQueueClient client, string queue, string sessionId, string sessionLock) : IDbQueueSession
{
    public string SessionId => sessionId;
    public Task<IReadOnlyList<DbQueueMessage>> ReceiveAsync(int maxMessages = 1, TimeSpan? maxWait = null, CancellationToken ct = default) =>
        client.ReceiveCoreAsync(queue, maxMessages, maxWait, sessionLock, ct);
    public async Task<string?> GetStateAsync(CancellationToken ct = default) =>
        (await client.CallAsync("getSessionState", new { queue, sessionLock }, ct)).GetProperty("state").GetString();
    public Task SetStateAsync(string? stateJson, CancellationToken ct = default) =>
        client.CallAsync("setSessionState", new SetState(queue, sessionLock, stateJson), ct);
    public async Task<DateTimeOffset> RenewLockAsync(CancellationToken ct = default) =>
        (await client.CallAsync("renewSessionLock", new { queue, sessionLock }, ct)).GetProperty("lockedUntilUtc").GetDateTimeOffset();
    // "state": null must be sent explicitly to clear the state.
    private sealed record SetState(string Queue, string SessionLock, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? State);
}
