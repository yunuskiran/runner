-- Version 17. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[ScheduleRuns] ADD [Day] date NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [Waiting] bit NOT NULL CONSTRAINT [DF_ScheduleRuns_Waiting] DEFAULT 0;
CREATE TABLE [dbo].[RunBaselines] (
    [ScheduleId] uniqueidentifier NOT NULL,
    [JobId] uniqueidentifier NOT NULL,
    [FinishedUtc] datetime2 NOT NULL,
    [FactsJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT [PK_RunBaselines] PRIMARY KEY ([ScheduleId])
);
CREATE TABLE [dbo].[RunDifferences] (
    [JobId] uniqueidentifier NOT NULL,
    [ScheduleId] uniqueidentifier NOT NULL,
    [FinishedUtc] datetime2 NOT NULL,
    [SinceJobId] uniqueidentifier NOT NULL,
    [SinceUtc] datetime2 NOT NULL,
    [ItemsJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT [PK_RunDifferences] PRIMARY KEY ([JobId])
);
CREATE INDEX [IX_ScheduleRuns_Waiting_DueUtc] ON [dbo].[ScheduleRuns] ([Waiting], [DueUtc]);
CREATE INDEX [IX_RunDifferences_FinishedUtc] ON [dbo].[RunDifferences] ([FinishedUtc]);
