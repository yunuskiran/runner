-- Version 20. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Jobs] ADD [Resource] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[Schedules] ADD [Resource] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
CREATE TABLE [dbo].[SharedResources] (
    [Name] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Claims] bigint NOT NULL,
    CONSTRAINT [PK_SharedResources] PRIMARY KEY ([Name])
);
CREATE TABLE [dbo].[ScheduleFailures] (
    [Id] uniqueidentifier NOT NULL,
    [ScheduleId] uniqueidentifier NOT NULL,
    [JobId] uniqueidentifier NOT NULL,
    [ErrorCode] nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Fingerprint] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [FailedUtc] datetime2 NOT NULL,
    [Solution] nvarchar(1000) COLLATE Latin1_General_100_BIN2 NULL,
    [SolvedBy] nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
    [SolvedUtc] datetime2 NULL,
    CONSTRAINT [PK_ScheduleFailures] PRIMARY KEY ([Id])
);
CREATE INDEX [IX_ScheduleFailures_ScheduleId_FailedUtc] ON [dbo].[ScheduleFailures] ([ScheduleId], [FailedUtc]);
CREATE INDEX [IX_ScheduleFailures_JobId] ON [dbo].[ScheduleFailures] ([JobId]);
EXEC(N'CREATE INDEX [IX_Jobs_Resource] ON [dbo].[Jobs] ([Resource]) WHERE [Resource] IS NOT NULL');
