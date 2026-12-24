-- Version 16. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Schedules] ADD [OverlapPolicy] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_Schedules_OverlapPolicy] DEFAULT N'Allow';
ALTER TABLE [dbo].[Schedules] ADD [LastJobId] uniqueidentifier NULL;
ALTER TABLE [dbo].[Schedules] ADD [Rule] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[Schedules] ADD [HolidayCalendar] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
ALTER TABLE [dbo].[ScheduleRuns] ADD [Overlapped] bit NOT NULL CONSTRAINT [DF_ScheduleRuns_Overlapped] DEFAULT 0;
ALTER TABLE [dbo].[Alerts] ADD [Routed] bit NOT NULL CONSTRAINT [DF_Alerts_Routed] DEFAULT 0;
CREATE TABLE [dbo].[HolidayCalendars] (
    [Name] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DaysOffJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DatesJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [UpdatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_HolidayCalendars] PRIMARY KEY ([Name])
);
CREATE TABLE [dbo].[Connections] (
    [Kind] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Name] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DefinitionJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SecretsCipher] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [Revision] int NOT NULL,
    [UpdatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_Connections] PRIMARY KEY ([Kind], [Name])
);
CREATE TABLE [dbo].[AlertRoutes] (
    [Id] uniqueidentifier NOT NULL,
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DefinitionJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SecretCipher] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [Enabled] bit NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    [Revision] int NOT NULL,
    CONSTRAINT [PK_AlertRoutes] PRIMARY KEY ([Id])
);
CREATE TABLE [dbo].[AlertDeliveries] (
    [Id] uniqueidentifier NOT NULL,
    [AlertId] uniqueidentifier NOT NULL,
    [RouteId] uniqueidentifier NOT NULL,
    [GroupKey] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    [State] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Attempts] int NOT NULL,
    [NextUtc] datetime2 NOT NULL,
    [Token] uniqueidentifier NULL,
    [LeaseUtc] datetime2 NULL,
    [Similar] int NOT NULL,
    [Error] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT [PK_AlertDeliveries] PRIMARY KEY ([Id])
);
GO
CREATE INDEX [IX_ScheduleRuns_JobId] ON [dbo].[ScheduleRuns] ([JobId]);
CREATE INDEX [IX_Alerts_Routed_CreatedUtc] ON [dbo].[Alerts] ([Routed], [CreatedUtc]);
CREATE UNIQUE INDEX [IX_AlertDeliveries_AlertId_RouteId] ON [dbo].[AlertDeliveries] ([AlertId], [RouteId]);
CREATE INDEX [IX_AlertDeliveries_State_NextUtc] ON [dbo].[AlertDeliveries] ([State], [NextUtc]);
CREATE INDEX [IX_AlertDeliveries_RouteId_GroupKey_CreatedUtc] ON [dbo].[AlertDeliveries] ([RouteId], [GroupKey], [CreatedUtc]);
CREATE INDEX [IX_AlertDeliveries_CreatedUtc] ON [dbo].[AlertDeliveries] ([CreatedUtc]);
