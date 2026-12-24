-- Version 15. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Schedules] ADD [WatchUnusual] bit NOT NULL CONSTRAINT [DF_Schedules_WatchUnusual] DEFAULT 0;
CREATE TABLE [dbo].[RunMeasurements] (
    [JobId] uniqueidentifier NOT NULL,
    [ScheduleId] uniqueidentifier NOT NULL,
    [FinishedUtc] datetime2 NOT NULL,
    [MeasuresJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [WarningsJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [UnusualJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [Accepted] bit NOT NULL,
    CONSTRAINT [PK_RunMeasurements] PRIMARY KEY ([JobId])
);
CREATE INDEX [IX_RunMeasurements_ScheduleId_FinishedUtc] ON [dbo].[RunMeasurements] ([ScheduleId], [FinishedUtc]);
