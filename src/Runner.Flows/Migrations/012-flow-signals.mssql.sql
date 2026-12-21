-- Version 12 (flows module). Applied by --upgrade-platform after module version 11. Transaction owned by the upgrade CLI.
CREATE TABLE [dbo].[FlowSignals] (
    [Id] uniqueidentifier NOT NULL,
    [JobId] uniqueidentifier NOT NULL,
    [Name] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [PayloadJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [By] nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_FlowSignals] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_FlowSignals_Jobs_JobId] FOREIGN KEY ([JobId]) REFERENCES [dbo].[Jobs] ([Id]) ON DELETE CASCADE
);
GO
CREATE UNIQUE INDEX [IX_FlowSignals_JobId_Name] ON [dbo].[FlowSignals] ([JobId], [Name]);
