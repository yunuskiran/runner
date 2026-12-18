namespace Runner.DbQueue.Abstractions;

/// <summary>
/// A Service Bus–style queue in the Runner database. Sends are an outbox: they become visible only if the current
/// attempt succeeds. Complete/DeadLetter take effect when the consuming attempt succeeds; a failed attempt's messages
/// return to the queue. Delivery is at least once: use <see cref="DbQueueMessage.MessageId"/> to deduplicate side effects.
/// </summary>
public interface IDbQueue
{
    /// <summary>Stages a message; returns its MessageId (generated when not supplied).</summary>
    Task<string> SendAsync(string queue, string body, DbQueueSendOptions? options = null, CancellationToken ct = default);
    /// <summary>Peek-locks up to <paramref name="maxMessages"/> (1–100) messages, waiting at most <paramref name="maxWait"/> (≤ 20 s). Not for session queues.</summary>
    Task<IReadOnlyList<DbQueueMessage>> ReceiveAsync(string queue, int maxMessages = 1, TimeSpan? maxWait = null, CancellationToken ct = default);
    /// <summary>Completes the message when this attempt succeeds.</summary>
    Task CompleteAsync(DbQueueMessage message, CancellationToken ct = default);
    /// <summary>Returns the message to the queue now; its delivery count stays incremented.</summary>
    Task AbandonAsync(DbQueueMessage message, CancellationToken ct = default);
    /// <summary>Moves the message to the dead-letter state with a reason (≤ 256 chars) when this attempt succeeds.</summary>
    Task DeadLetterAsync(DbQueueMessage message, string reason, CancellationToken ct = default);
    /// <summary>Extends the message lock; returns the new expiry.</summary>
    Task<DateTimeOffset> RenewLockAsync(DbQueueMessage message, CancellationToken ct = default);
    /// <summary>Locks the named session, or the free session with the oldest message. Null when none is free.</summary>
    Task<IDbQueueSession?> AcceptSessionAsync(string queue, string? sessionId = null, CancellationToken ct = default);
}

/// <summary>A session locked for this attempt. Settle its messages through <see cref="IDbQueue"/>.</summary>
public interface IDbQueueSession
{
    /// <summary>The locked session's ID.</summary>
    string SessionId { get; }
    /// <summary>Peek-locks this session's next messages in order.</summary>
    Task<IReadOnlyList<DbQueueMessage>> ReceiveAsync(int maxMessages = 1, TimeSpan? maxWait = null, CancellationToken ct = default);
    /// <summary>The stored session state, or the state this attempt set.</summary>
    Task<string?> GetStateAsync(CancellationToken ct = default);
    /// <summary>Replaces the session state when this attempt succeeds.</summary>
    Task SetStateAsync(string? stateJson, CancellationToken ct = default);
    /// <summary>Extends the session lock; returns the new expiry.</summary>
    Task<DateTimeOffset> RenewLockAsync(CancellationToken ct = default);
}

/// <summary>Optional send settings.</summary>
/// <param name="MessageId">Stable ID used for duplicate detection; generated when null.</param>
/// <param name="CorrelationId">Free-form correlation ID.</param>
/// <param name="SessionId">Required for session queues; orders delivery within the session.</param>
/// <param name="Properties">String application properties (≤ 16 KiB in total).</param>
/// <param name="Delay">Scheduled delivery delay.</param>
/// <param name="TimeToLive">Expiry after which the message is dead-lettered.</param>
public sealed record DbQueueSendOptions(string? MessageId = null, string? CorrelationId = null, string? SessionId = null,
    IReadOnlyDictionary<string, string>? Properties = null, TimeSpan? Delay = null, TimeSpan? TimeToLive = null);

/// <summary>A peek-locked message.</summary>
/// <param name="Queue">The queue it was received from.</param>
/// <param name="MessageId">The message ID; deduplicate external side effects with it.</param>
/// <param name="LockToken">Opaque lock token; valid only for the attempt that received the message.</param>
/// <param name="SequenceNumber">Monotonic sequence number assigned at publish.</param>
/// <param name="Body">The message body.</param>
/// <param name="CorrelationId">Correlation ID, if any.</param>
/// <param name="SessionId">Session ID, if any.</param>
/// <param name="Properties">Application properties.</param>
/// <param name="DeliveryCount">How many times the message has been locked, this delivery included.</param>
/// <param name="EnqueuedTime">When it was published.</param>
/// <param name="LockedUntil">When the lock expires unless renewed.</param>
public sealed record DbQueueMessage(string Queue, string MessageId, string LockToken, long SequenceNumber, string Body, string? CorrelationId,
    string? SessionId, IReadOnlyDictionary<string, string> Properties, int DeliveryCount, DateTimeOffset EnqueuedTime, DateTimeOffset LockedUntil);

/// <summary>The payload of a job started by a topic subscription.</summary>
/// <param name="Queue">The topic.</param>
/// <param name="Subscription">The subscription name.</param>
/// <param name="MessageId">The message ID; deduplicate external side effects with it.</param>
/// <param name="CorrelationId">Correlation ID, if any.</param>
/// <param name="SessionId">Session ID, if any.</param>
/// <param name="SequenceNumber">Sequence number assigned at publish.</param>
/// <param name="Properties">Application properties.</param>
/// <param name="Body">The message body.</param>
/// <param name="EnqueuedUtc">When it was published.</param>
public sealed record DbQueueDelivery(string Queue, string Subscription, string MessageId, string? CorrelationId, string? SessionId,
    long SequenceNumber, IReadOnlyDictionary<string, string> Properties, string Body, DateTimeOffset EnqueuedUtc);
