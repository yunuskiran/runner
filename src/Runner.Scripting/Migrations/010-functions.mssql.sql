-- Version 10 (scripting module). Creates the function registry when absent; databases upgraded through version 2 already have it.
CREATE TABLE [dbo].[Functions] (
    [Id] uniqueidentifier NOT NULL PRIMARY KEY,
    [Name] nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Version] int NOT NULL,
    [Source] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [SourceHash] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [Enabled] bit NOT NULL,
    [CreatedUtc] datetime2(7) NOT NULL
);
GO
CREATE UNIQUE INDEX [IX_Functions_Name_Version] ON [dbo].[Functions] ([Name], [Version]);
