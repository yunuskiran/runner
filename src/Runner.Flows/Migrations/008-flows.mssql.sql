-- Version 8 (flows module). Applied by --upgrade-platform after core version 7. Transaction owned by the upgrade CLI.
CREATE TABLE [dbo].[Flows] (
    [Id] uniqueidentifier NOT NULL,
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Version] int NOT NULL,
    [DefinitionJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [DefinitionHash] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Enabled] bit NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_Flows] PRIMARY KEY ([Id])
);
GO
CREATE UNIQUE INDEX [IX_Flows_Name_Version] ON [dbo].[Flows] ([Name], [Version]);
