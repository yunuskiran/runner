-- Version 19. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "ReadyBy" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "InputFiles" TEXT NULL;
ALTER TABLE "Alerts" ADD COLUMN "Detail" TEXT NULL;
ALTER TABLE "FileTriggers" ADD COLUMN "Mode" TEXT NOT NULL DEFAULT 'Each';
CREATE TABLE "ScheduleForecasts" (
    "ScheduleId" TEXT NOT NULL,
    "CheckUtc" TEXT NOT NULL,
    "ExpectedUtc" TEXT NULL,
    "WarnedUtc" TEXT NULL,
    CONSTRAINT "PK_ScheduleForecasts" PRIMARY KEY ("ScheduleId")
);
CREATE INDEX "IX_ScheduleForecasts_CheckUtc" ON "ScheduleForecasts" ("CheckUtc");
