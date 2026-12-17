-- Version 11 (dbqueue module). Applied by --upgrade-platform after module version 10. Transaction owned by the upgrade CLI.
CREATE TABLE [dbo].[DbQueues] (
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Kind] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [RequiresSession] bit NOT NULL,
    [Enabled] bit NOT NULL,
    [LockSeconds] int NOT NULL,
    [MaxDeliveryCount] int NOT NULL,
    [DefaultTtlSeconds] int NULL,
    [DuplicateWindowSeconds] int NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_DbQueues] PRIMARY KEY ([Name])
);
GO
CREATE TABLE [dbo].[DbQueueSubscriptions] (
    [Id] uniqueidentifier NOT NULL,
    [QueueName] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [TargetKind] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [JobType] nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
    [PackageId] nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
    [FlowName] nvarchar(120) COLLATE Latin1_General_100_BIN2 NULL,
    [FlowVersion] int NULL,
    [Enabled] bit NOT NULL,
    [MaxAttempts] int NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_DbQueueSubscriptions] PRIMARY KEY ([Id])
);
GO
CREATE TABLE [dbo].[DbQueueMessages] (
    [SequenceNumber] bigint IDENTITY(1,1) NOT NULL,
    [Id] uniqueidentifier NOT NULL,
    [QueueName] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SubscriptionId] uniqueidentifier NULL,
    [MessageId] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [CorrelationId] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    [SessionId] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    [Body] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [PropertiesJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [State] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [EnqueuedUtc] datetime2 NOT NULL,
    [VisibleUtc] datetime2 NOT NULL,
    [ExpiresUtc] datetime2 NULL,
    [DeliveryCount] int NOT NULL,
    [LockToken] uniqueidentifier NULL,
    [LockedUntilUtc] datetime2 NULL,
    [LockOwnerJobId] uniqueidentifier NULL,
    [LockOwnerLeaseToken] uniqueidentifier NULL,
    [DeadLetterReason] nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
    [SourceJobId] uniqueidentifier NULL,
    [SourceLeaseToken] uniqueidentifier NULL,
    [SettledByLeaseToken] uniqueidentifier NULL,
    [SettleAction] nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
    [SettleReason] nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
    [DelaySeconds] int NULL,
    [TtlSeconds] int NULL,
    CONSTRAINT [PK_DbQueueMessages] PRIMARY KEY ([SequenceNumber])
);
GO
CREATE TABLE [dbo].[DbQueueSessions] (
    [QueueName] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SubscriptionId] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SessionId] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [LockToken] uniqueidentifier NULL,
    [LockedUntilUtc] datetime2 NULL,
    [LockOwnerJobId] uniqueidentifier NULL,
    [LockOwnerLeaseToken] uniqueidentifier NULL,
    [InFlightJobId] uniqueidentifier NULL,
    [StateJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [PendingStateJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [PendingStateLeaseToken] uniqueidentifier NULL,
    [UpdatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_DbQueueSessions] PRIMARY KEY ([QueueName], [SubscriptionId], [SessionId])
);
GO
CREATE TABLE [dbo].[DbQueueDuplicates] (
    [QueueName] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [MessageId] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [ExpiresUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_DbQueueDuplicates] PRIMARY KEY ([QueueName], [MessageId])
);
GO
CREATE UNIQUE INDEX [IX_DbQueueSubscriptions_QueueName_Name] ON [dbo].[DbQueueSubscriptions] ([QueueName], [Name]);
GO
CREATE UNIQUE INDEX [IX_DbQueueMessages_Id] ON [dbo].[DbQueueMessages] ([Id]);
GO
CREATE INDEX [IX_DbQueueMessages_QueueName_SubscriptionId_State_VisibleUtc] ON [dbo].[DbQueueMessages] ([QueueName], [SubscriptionId], [State], [VisibleUtc]);
GO
CREATE INDEX [IX_DbQueueMessages_SourceJobId] ON [dbo].[DbQueueMessages] ([SourceJobId]);
GO
CREATE INDEX [IX_DbQueueMessages_LockOwnerJobId] ON [dbo].[DbQueueMessages] ([LockOwnerJobId]);
GO
CREATE INDEX [IX_DbQueueMessages_SubscriptionId_State_SequenceNumber] ON [dbo].[DbQueueMessages] ([SubscriptionId], [State], [SequenceNumber]);
GO
CREATE INDEX [IX_DbQueueMessages_State_ExpiresUtc] ON [dbo].[DbQueueMessages] ([State], [ExpiresUtc]);
GO
CREATE INDEX [IX_DbQueueMessages_QueueName_SessionId_SequenceNumber] ON [dbo].[DbQueueMessages] ([QueueName], [SessionId], [SequenceNumber]);
GO
CREATE INDEX [IX_DbQueueSessions_LockOwnerJobId] ON [dbo].[DbQueueSessions] ([LockOwnerJobId]);
GO
CREATE INDEX [IX_DbQueueSessions_InFlightJobId] ON [dbo].[DbQueueSessions] ([InFlightJobId]);
GO
CREATE INDEX [IX_DbQueueDuplicates_ExpiresUtc] ON [dbo].[DbQueueDuplicates] ([ExpiresUtc]);
