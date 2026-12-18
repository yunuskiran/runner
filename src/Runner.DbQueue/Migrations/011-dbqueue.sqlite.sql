-- Version 11 (dbqueue module). Applied by --upgrade-platform after module version 10. Transaction owned by the upgrade CLI.
CREATE TABLE "DbQueues" (
    "Name" TEXT NOT NULL,
    "Kind" TEXT NOT NULL,
    "RequiresSession" INTEGER NOT NULL,
    "Enabled" INTEGER NOT NULL,
    "LockSeconds" INTEGER NOT NULL,
    "MaxDeliveryCount" INTEGER NOT NULL,
    "DefaultTtlSeconds" INTEGER NULL,
    "DuplicateWindowSeconds" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_DbQueues" PRIMARY KEY ("Name")
);
CREATE TABLE "DbQueueSubscriptions" (
    "Id" TEXT NOT NULL,
    "QueueName" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "TargetKind" TEXT NOT NULL,
    "JobType" TEXT NULL,
    "PackageId" TEXT NULL,
    "FlowName" TEXT NULL,
    "FlowVersion" INTEGER NULL,
    "Enabled" INTEGER NOT NULL,
    "MaxAttempts" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_DbQueueSubscriptions" PRIMARY KEY ("Id")
);
CREATE TABLE "DbQueueMessages" (
    "SequenceNumber" INTEGER NOT NULL CONSTRAINT "PK_DbQueueMessages" PRIMARY KEY AUTOINCREMENT,
    "Id" TEXT NOT NULL,
    "QueueName" TEXT NOT NULL,
    "SubscriptionId" TEXT NULL,
    "MessageId" TEXT NOT NULL,
    "CorrelationId" TEXT NULL,
    "SessionId" TEXT NULL,
    "Body" TEXT NOT NULL,
    "PropertiesJson" TEXT NULL,
    "State" TEXT NOT NULL,
    "EnqueuedUtc" TEXT NOT NULL,
    "VisibleUtc" TEXT NOT NULL,
    "ExpiresUtc" TEXT NULL,
    "DeliveryCount" INTEGER NOT NULL,
    "LockToken" TEXT NULL,
    "LockedUntilUtc" TEXT NULL,
    "LockOwnerJobId" TEXT NULL,
    "LockOwnerLeaseToken" TEXT NULL,
    "DeadLetterReason" TEXT NULL,
    "SourceJobId" TEXT NULL,
    "SourceLeaseToken" TEXT NULL,
    "SettledByLeaseToken" TEXT NULL,
    "SettleAction" TEXT NULL,
    "SettleReason" TEXT NULL,
    "DelaySeconds" INTEGER NULL,
    "TtlSeconds" INTEGER NULL
);
CREATE TABLE "DbQueueSessions" (
    "QueueName" TEXT NOT NULL,
    "SubscriptionId" TEXT NOT NULL,
    "SessionId" TEXT NOT NULL,
    "LockToken" TEXT NULL,
    "LockedUntilUtc" TEXT NULL,
    "LockOwnerJobId" TEXT NULL,
    "LockOwnerLeaseToken" TEXT NULL,
    "InFlightJobId" TEXT NULL,
    "StateJson" TEXT NULL,
    "PendingStateJson" TEXT NULL,
    "PendingStateLeaseToken" TEXT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_DbQueueSessions" PRIMARY KEY ("QueueName", "SubscriptionId", "SessionId")
);
CREATE TABLE "DbQueueDuplicates" (
    "QueueName" TEXT NOT NULL,
    "MessageId" TEXT NOT NULL,
    "ExpiresUtc" TEXT NOT NULL,
    CONSTRAINT "PK_DbQueueDuplicates" PRIMARY KEY ("QueueName", "MessageId")
);
CREATE UNIQUE INDEX "IX_DbQueueSubscriptions_QueueName_Name" ON "DbQueueSubscriptions" ("QueueName", "Name");
CREATE UNIQUE INDEX "IX_DbQueueMessages_Id" ON "DbQueueMessages" ("Id");
CREATE INDEX "IX_DbQueueMessages_QueueName_SubscriptionId_State_VisibleUtc" ON "DbQueueMessages" ("QueueName", "SubscriptionId", "State", "VisibleUtc");
CREATE INDEX "IX_DbQueueMessages_SourceJobId" ON "DbQueueMessages" ("SourceJobId");
CREATE INDEX "IX_DbQueueMessages_LockOwnerJobId" ON "DbQueueMessages" ("LockOwnerJobId");
CREATE INDEX "IX_DbQueueMessages_SubscriptionId_State_SequenceNumber" ON "DbQueueMessages" ("SubscriptionId", "State", "SequenceNumber");
CREATE INDEX "IX_DbQueueMessages_State_ExpiresUtc" ON "DbQueueMessages" ("State", "ExpiresUtc");
CREATE INDEX "IX_DbQueueMessages_QueueName_SessionId_SequenceNumber" ON "DbQueueMessages" ("QueueName", "SessionId", "SequenceNumber");
CREATE INDEX "IX_DbQueueSessions_LockOwnerJobId" ON "DbQueueSessions" ("LockOwnerJobId");
CREATE INDEX "IX_DbQueueSessions_InFlightJobId" ON "DbQueueSessions" ("InFlightJobId");
CREATE INDEX "IX_DbQueueDuplicates_ExpiresUtc" ON "DbQueueDuplicates" ("ExpiresUtc");
