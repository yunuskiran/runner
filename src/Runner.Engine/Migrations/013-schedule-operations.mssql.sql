-- Version 13. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Jobs] ADD [WakeRequested] bit NOT NULL CONSTRAINT [DF_Jobs_WakeRequested] DEFAULT 0;
ALTER TABLE [dbo].[Schedules] ADD
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NULL,
    [DeadlineSeconds] int NULL,
    [Revision] int NOT NULL CONSTRAINT [DF_Schedules_Revision] DEFAULT 0;
ALTER TABLE [dbo].[Alerts] ADD [ScheduleId] uniqueidentifier NULL;
CREATE TABLE [dbo].[ScheduleRuns] (
    [Id] uniqueidentifier NOT NULL,
    [ScheduleId] uniqueidentifier NOT NULL,
    [DueUtc] datetime2 NOT NULL,
    [JobId] uniqueidentifier NULL,
    [Manual] bit NOT NULL,
    [CheckUtc] datetime2 NULL,
    [Missed] bit NOT NULL,
    CONSTRAINT [PK_ScheduleRuns] PRIMARY KEY ([Id])
);
CREATE UNIQUE INDEX [IX_ScheduleRuns_ScheduleId_DueUtc_Manual] ON [dbo].[ScheduleRuns] ([ScheduleId], [DueUtc], [Manual]);
CREATE INDEX [IX_ScheduleRuns_CheckUtc] ON [dbo].[ScheduleRuns] ([CheckUtc]);
CREATE INDEX [IX_ScheduleRuns_DueUtc] ON [dbo].[ScheduleRuns] ([DueUtc]);
