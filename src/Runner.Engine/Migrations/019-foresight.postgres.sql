-- Version 19. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "ReadyBy" character varying(5) NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "InputFiles" text NULL;
ALTER TABLE "Alerts" ADD COLUMN "Detail" text NULL;
ALTER TABLE "FileTriggers" ADD COLUMN "Mode" character varying(16) NOT NULL DEFAULT 'Each';
CREATE TABLE "ScheduleForecasts" (
    "ScheduleId" uuid NOT NULL,
    "CheckUtc" timestamp with time zone NOT NULL,
    "ExpectedUtc" timestamp with time zone NULL,
    "WarnedUtc" timestamp with time zone NULL,
    CONSTRAINT "PK_ScheduleForecasts" PRIMARY KEY ("ScheduleId")
);
CREATE INDEX "IX_ScheduleForecasts_CheckUtc" ON "ScheduleForecasts" ("CheckUtc");
