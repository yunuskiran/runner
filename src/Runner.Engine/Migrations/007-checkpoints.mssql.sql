-- Version 7. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
CREATE TABLE [dbo].[Checkpoints] (
    [JobId] uniqueidentifier NOT NULL,
    [Key] nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [ValueJson] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [LeaseToken] uniqueidentifier NOT NULL,
    [CreatedUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_Checkpoints] PRIMARY KEY ([JobId], [Key])
);
