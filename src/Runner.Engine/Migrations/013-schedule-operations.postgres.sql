-- Version 13. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Jobs" ADD COLUMN "WakeRequested" boolean NOT NULL DEFAULT FALSE;
ALTER TABLE "Schedules" ADD COLUMN "Name" character varying(120) NULL;
ALTER TABLE "Schedules" ADD COLUMN "DeadlineSeconds" integer NULL;
ALTER TABLE "Schedules" ADD COLUMN "Revision" integer NOT NULL DEFAULT 0;
ALTER TABLE "Alerts" ADD COLUMN "ScheduleId" uuid NULL;
CREATE TABLE "ScheduleRuns" (
    "Id" uuid NOT NULL,
    "ScheduleId" uuid NOT NULL,
    "DueUtc" timestamp with time zone NOT NULL,
    "JobId" uuid NULL,
    "Manual" boolean NOT NULL,
    "CheckUtc" timestamp with time zone NULL,
    "Missed" boolean NOT NULL,
    CONSTRAINT "PK_ScheduleRuns" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX "IX_ScheduleRuns_ScheduleId_DueUtc_Manual" ON "ScheduleRuns" ("ScheduleId", "DueUtc", "Manual");
CREATE INDEX "IX_ScheduleRuns_CheckUtc" ON "ScheduleRuns" ("CheckUtc");
CREATE INDEX "IX_ScheduleRuns_DueUtc" ON "ScheduleRuns" ("DueUtc");
