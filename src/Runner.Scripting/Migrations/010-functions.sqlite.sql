-- Version 10 (scripting module). Creates the function registry when absent; databases upgraded through version 2 already have it.
CREATE TABLE "Functions" (
    "Id" TEXT NOT NULL PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "Version" INTEGER NOT NULL,
    "Source" TEXT NOT NULL,
    "SourceHash" TEXT NOT NULL,
    "Enabled" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL
);
CREATE UNIQUE INDEX "IX_Functions_Name_Version" ON "Functions" ("Name", "Version");
