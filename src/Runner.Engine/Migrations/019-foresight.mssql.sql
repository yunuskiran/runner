-- Version 19. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Schedules] ADD [ReadyBy] nvarchar(5) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [InputFiles] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[Alerts] ADD [Detail] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[FileTriggers] ADD [Mode] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_FileTriggers_Mode] DEFAULT N'Each';
CREATE TABLE [dbo].[ScheduleForecasts] (
    [ScheduleId] uniqueidentifier NOT NULL,
    [CheckUtc] datetime2 NOT NULL,
    [ExpectedUtc] datetime2 NULL,
    [WarnedUtc] datetime2 NULL,
    CONSTRAINT [PK_ScheduleForecasts] PRIMARY KEY ([ScheduleId])
);
CREATE INDEX [IX_ScheduleForecasts_CheckUtc] ON [dbo].[ScheduleForecasts] ([CheckUtc]);
