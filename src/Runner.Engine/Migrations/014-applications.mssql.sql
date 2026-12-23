-- Version 14. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE [dbo].[Schedules] ADD [MaxAttempts] int NOT NULL CONSTRAINT [DF_Schedules_MaxAttempts] DEFAULT 5;
CREATE TABLE [dbo].[Applications] (
    [Name] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DefinitionJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Revision] int NOT NULL,
    [UpdatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_Applications] PRIMARY KEY ([Name])
);
