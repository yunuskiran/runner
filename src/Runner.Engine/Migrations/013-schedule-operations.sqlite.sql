-- Version 13. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Jobs" ADD COLUMN "WakeRequested" INTEGER NOT NULL DEFAULT 0;
ALTER TABLE "Schedules" ADD COLUMN "Name" TEXT NULL;
ALTER TABLE "Schedules" ADD COLUMN "DeadlineSeconds" INTEGER NULL;
ALTER TABLE "Schedules" ADD COLUMN "Revision" INTEGER NOT NULL DEFAULT 0;
ALTER TABLE "Alerts" ADD COLUMN "ScheduleId" TEXT NULL;
CREATE TABLE "ScheduleRuns" (
    "Id" TEXT NOT NULL,
    "ScheduleId" TEXT NOT NULL,
    "DueUtc" TEXT NOT NULL,
    "JobId" TEXT NULL,
    "Manual" INTEGER NOT NULL,
    "CheckUtc" TEXT NULL,
    "Missed" INTEGER NOT NULL,
    CONSTRAINT "PK_ScheduleRuns" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX "IX_ScheduleRuns_ScheduleId_DueUtc_Manual" ON "ScheduleRuns" ("ScheduleId", "DueUtc", "Manual");
CREATE INDEX "IX_ScheduleRuns_CheckUtc" ON "ScheduleRuns" ("CheckUtc");
CREATE INDEX "IX_ScheduleRuns_DueUtc" ON "ScheduleRuns" ("DueUtc");
