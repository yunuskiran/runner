-- Version 8 (flows module). Applied by --upgrade-platform after core version 7. Transaction owned by the upgrade CLI.
CREATE TABLE "Flows" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Flows" PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "Version" INTEGER NOT NULL,
    "DefinitionJson" TEXT NOT NULL,
    "DefinitionHash" TEXT NOT NULL,
    "Enabled" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL
);
CREATE UNIQUE INDEX "IX_Flows_Name_Version" ON "Flows" ("Name", "Version");
