-- Version 18. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Schedules] ADD [OnSuccessId] uniqueidentifier NULL;
ALTER TABLE [dbo].[Schedules] ADD [OnFailureId] uniqueidentifier NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [Cause] nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [CauseId] uniqueidentifier NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [InputFile] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[AlertRoutes] ADD [NextSummaryUtc] datetime2 NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [Follow] bit NOT NULL CONSTRAINT [DF_ScheduleRuns_Follow] DEFAULT 0;
CREATE TABLE [dbo].[MaintenanceWindows] (
    [Id] uniqueidentifier NOT NULL,
    [FromUtc] datetime2 NOT NULL,
    [ToUtc] datetime2 NOT NULL,
    [Note] nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_MaintenanceWindows] PRIMARY KEY ([Id])
);
CREATE TABLE [dbo].[FileTriggers] (
    [Id] uniqueidentifier NOT NULL,
    [ScheduleId] uniqueidentifier NOT NULL,
    [Folder] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Pattern] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SettleSeconds] int NOT NULL,
    [IncludeExisting] bit NOT NULL,
    [Enabled] bit NOT NULL,
    [Ready] bit NOT NULL,
    [Revision] int NOT NULL,
    [LastFileUtc] datetime2 NULL,
    [Problem] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [PK_FileTriggers] PRIMARY KEY ([Id])
);
CREATE TABLE [dbo].[FileArrivals] (
    [TriggerId] uniqueidentifier NOT NULL,
    [Name] nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Length] bigint NOT NULL,
    [WrittenUtc] datetime2 NOT NULL,
    [ChangedUtc] datetime2 NOT NULL,
    [Handled] bit NOT NULL,
    [GoneUtc] datetime2 NULL,
    CONSTRAINT [PK_FileArrivals] PRIMARY KEY ([TriggerId], [Name])
);
CREATE INDEX [IX_ScheduleRuns_Follow_DueUtc] ON [dbo].[ScheduleRuns] ([Follow], [DueUtc]);
CREATE INDEX [IX_MaintenanceWindows_ToUtc] ON [dbo].[MaintenanceWindows] ([ToUtc]);
CREATE INDEX [IX_FileTriggers_ScheduleId] ON [dbo].[FileTriggers] ([ScheduleId]);
