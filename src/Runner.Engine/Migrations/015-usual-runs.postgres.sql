-- Version 15. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "WatchUnusual" boolean NOT NULL DEFAULT FALSE;
CREATE TABLE "RunMeasurements" (
    "JobId" uuid NOT NULL,
    "ScheduleId" uuid NOT NULL,
    "FinishedUtc" timestamp with time zone NOT NULL,
    "MeasuresJson" text NOT NULL,
    "WarningsJson" text NULL,
    "UnusualJson" text NULL,
    "Accepted" boolean NOT NULL,
    CONSTRAINT "PK_RunMeasurements" PRIMARY KEY ("JobId")
);
CREATE INDEX "IX_RunMeasurements_ScheduleId_FinishedUtc" ON "RunMeasurements" ("ScheduleId", "FinishedUtc");
