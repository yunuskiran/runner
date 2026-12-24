-- Version 15. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "WatchUnusual" INTEGER NOT NULL DEFAULT 0;
CREATE TABLE "RunMeasurements" (
    "JobId" TEXT NOT NULL,
    "ScheduleId" TEXT NOT NULL,
    "FinishedUtc" TEXT NOT NULL,
    "MeasuresJson" TEXT NOT NULL,
    "WarningsJson" TEXT NULL,
    "UnusualJson" TEXT NULL,
    "Accepted" INTEGER NOT NULL,
    CONSTRAINT "PK_RunMeasurements" PRIMARY KEY ("JobId")
);
CREATE INDEX "IX_RunMeasurements_ScheduleId_FinishedUtc" ON "RunMeasurements" ("ScheduleId", "FinishedUtc");
