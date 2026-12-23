-- Version 14. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "MaxAttempts" INTEGER NOT NULL DEFAULT 5;
CREATE TABLE "Applications" (
    "Name" TEXT NOT NULL,
    "DefinitionJson" TEXT NOT NULL,
    "Revision" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_Applications" PRIMARY KEY ("Name")
);
