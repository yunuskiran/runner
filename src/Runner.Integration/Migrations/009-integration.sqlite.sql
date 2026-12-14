-- Version 9 (integration module). Applied by --upgrade-platform after version 8. Transaction owned by the upgrade CLI.
CREATE TABLE "Integrations" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Integrations" PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "Version" INTEGER NOT NULL,
    "DefinitionJson" TEXT NOT NULL,
    "DefinitionHash" TEXT NOT NULL,
    "Enabled" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL
);
CREATE UNIQUE INDEX "IX_Integrations_Name_Version" ON "Integrations" ("Name", "Version");
CREATE TABLE "IntegrationStates" (
    "Name" TEXT NOT NULL CONSTRAINT "PK_IntegrationStates" PRIMARY KEY,
    "Watermark" TEXT NULL,
    "WatermarkUpdatedUtc" TEXT NULL,
    "RunToken" TEXT NULL,
    "RunLeaseUtc" TEXT NULL,
    "LastJobId" TEXT NULL,
    "LastRowsRead" INTEGER NOT NULL,
    "LastRowsWritten" INTEGER NOT NULL,
    "LastFinishedUtc" TEXT NULL
);
