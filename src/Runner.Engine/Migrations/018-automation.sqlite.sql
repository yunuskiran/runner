-- Version 18. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "OnSuccessId" TEXT NULL;
ALTER TABLE "Schedules" ADD COLUMN "OnFailureId" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Cause" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "CauseId" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "InputFile" TEXT NULL;
ALTER TABLE "AlertRoutes" ADD COLUMN "NextSummaryUtc" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Follow" INTEGER NOT NULL DEFAULT 0;
CREATE TABLE "MaintenanceWindows" (
    "Id" TEXT NOT NULL,
    "FromUtc" TEXT NOT NULL,
    "ToUtc" TEXT NOT NULL,
    "Note" TEXT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_MaintenanceWindows" PRIMARY KEY ("Id")
);
CREATE TABLE "FileTriggers" (
    "Id" TEXT NOT NULL,
    "ScheduleId" TEXT NOT NULL,
    "Folder" TEXT NOT NULL,
    "Pattern" TEXT NOT NULL,
    "SettleSeconds" INTEGER NOT NULL,
    "IncludeExisting" INTEGER NOT NULL,
    "Enabled" INTEGER NOT NULL,
    "Ready" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL,
    "LastFileUtc" TEXT NULL,
    "Problem" TEXT NULL,
    CONSTRAINT "PK_FileTriggers" PRIMARY KEY ("Id")
);
CREATE TABLE "FileArrivals" (
    "TriggerId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "Length" INTEGER NOT NULL,
    "WrittenUtc" TEXT NOT NULL,
    "ChangedUtc" TEXT NOT NULL,
    "Handled" INTEGER NOT NULL,
    "GoneUtc" TEXT NULL,
    CONSTRAINT "PK_FileArrivals" PRIMARY KEY ("TriggerId", "Name")
);
CREATE INDEX "IX_ScheduleRuns_Follow_DueUtc" ON "ScheduleRuns" ("Follow", "DueUtc");
CREATE INDEX "IX_MaintenanceWindows_ToUtc" ON "MaintenanceWindows" ("ToUtc");
CREATE INDEX "IX_FileTriggers_ScheduleId" ON "FileTriggers" ("ScheduleId");
