namespace Runner.DbQueue;

public static class DbQueueKinds { public const string Queue = "queue", Topic = "topic"; }
public static class DbQueueStates { public const string Staged = "Staged", Ready = "Ready", Locked = "Locked", DeadLetter = "DeadLetter"; }

/// <summary>A named queue (pull, peek-lock) or topic (push to subscriptions). The kind never changes after creation.</summary>
public sealed class DbQueueEntity
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = DbQueueKinds.Queue;
    public bool RequiresSession { get; set; }
    public bool Enabled { get; set; } = true;
    public int LockSeconds { get; set; } = 60;
    public int MaxDeliveryCount { get; set; } = 10;
    public int? DefaultTtlSeconds { get; set; }
    public int DuplicateWindowSeconds { get; set; } = 600;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A topic subscription that delivers every message as one job (a plugin job type or a pinned flow version).</summary>
public sealed class DbQueueSubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string QueueName { get; set; } = "";
    public string Name { get; set; } = "";
    public string TargetKind { get; set; } = "job";
    public string? JobType { get; set; }
    public string? PackageId { get; set; }
    public string? FlowName { get; set; }
    public int? FlowVersion { get; set; }
    public bool Enabled { get; set; } = true;
    public int MaxAttempts { get; set; } = 5;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// One message. <see cref="SequenceNumber"/> is the database-assigned FIFO order. Staged rows belong to the attempt that
/// sent them (<see cref="SourceLeaseToken"/>) and become Ready only when that attempt succeeds.
/// </summary>
public sealed class DbQueueMessage
{
    public long SequenceNumber { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string QueueName { get; set; } = "";
    public Guid? SubscriptionId { get; set; }
    public string MessageId { get; set; } = "";
    public string? CorrelationId { get; set; }
    public string? SessionId { get; set; }
    public string Body { get; set; } = "";
    public string? PropertiesJson { get; set; }
    public string State { get; set; } = DbQueueStates.Staged;
    public DateTime EnqueuedUtc { get; set; } = DateTime.UtcNow;
    public DateTime VisibleUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresUtc { get; set; }
    public int DeliveryCount { get; set; }
    public Guid? LockToken { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public Guid? LockOwnerJobId { get; set; }
    public Guid? LockOwnerLeaseToken { get; set; }
    public string? DeadLetterReason { get; set; }
    public Guid? SourceJobId { get; set; }
    public Guid? SourceLeaseToken { get; set; }
    public Guid? SettledByLeaseToken { get; set; }
    public string? SettleAction { get; set; }
    public string? SettleReason { get; set; }
    public int? DelaySeconds { get; set; }
    public int? TtlSeconds { get; set; }
}

/// <summary>Session lock and state. <see cref="SubscriptionId"/> is empty for a queue, or the subscription ID ("N") for a topic.</summary>
public sealed class DbQueueSessionRow
{
    public string QueueName { get; set; } = "";
    public string SubscriptionId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public Guid? LockToken { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public Guid? LockOwnerJobId { get; set; }
    public Guid? LockOwnerLeaseToken { get; set; }
    public Guid? InFlightJobId { get; set; }
    public string? StateJson { get; set; }
    public string? PendingStateJson { get; set; }
    public Guid? PendingStateLeaseToken { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Remembers a published MessageId for the queue's duplicate-detection window, even after the message is gone.</summary>
public sealed class DbQueueDuplicate
{
    public string QueueName { get; set; } = "";
    public string MessageId { get; set; } = "";
    public DateTime ExpiresUtc { get; set; }
}
