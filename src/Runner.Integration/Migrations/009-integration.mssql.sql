-- Version 9 (integration module). Applied by --upgrade-platform after version 8. Transaction owned by the upgrade CLI.
CREATE TABLE [dbo].[Integrations] (
    [Id] uniqueidentifier NOT NULL,
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Version] int NOT NULL,
    [DefinitionJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DefinitionHash] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Enabled] bit NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_Integrations] PRIMARY KEY ([Id])
);
GO
CREATE UNIQUE INDEX [IX_Integrations_Name_Version] ON [dbo].[Integrations] ([Name], [Version]);
GO
CREATE TABLE [dbo].[IntegrationStates] (
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Watermark] nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
    [WatermarkUpdatedUtc] datetime2 NULL,
    [RunToken] uniqueidentifier NULL,
    [RunLeaseUtc] datetime2 NULL,
    [LastJobId] uniqueidentifier NULL,
    [LastRowsRead] bigint NOT NULL,
    [LastRowsWritten] bigint NOT NULL,
    [LastFinishedUtc] datetime2 NULL,
    CONSTRAINT [PK_IntegrationStates] PRIMARY KEY ([Name])
);
