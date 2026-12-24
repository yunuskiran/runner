-- Version 20. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Jobs" ADD COLUMN "Resource" character varying(64) NULL;
ALTER TABLE "Schedules" ADD COLUMN "Resource" character varying(64) NULL;
CREATE TABLE "SharedResources" (
    "Name" character varying(64) NOT NULL,
    "Claims" bigint NOT NULL,
    CONSTRAINT "PK_SharedResources" PRIMARY KEY ("Name")
);
CREATE TABLE "ScheduleFailures" (
    "Id" uuid NOT NULL,
    "ScheduleId" uuid NOT NULL,
    "JobId" uuid NOT NULL,
    "ErrorCode" character varying(256) NOT NULL,
    "Fingerprint" character varying(16) NOT NULL,
    "FailedUtc" timestamp with time zone NOT NULL,
    "Solution" character varying(1000) NULL,
    "SolvedBy" character varying(256) NULL,
    "SolvedUtc" timestamp with time zone NULL,
    CONSTRAINT "PK_ScheduleFailures" PRIMARY KEY ("Id")
);
CREATE INDEX "IX_ScheduleFailures_ScheduleId_FailedUtc" ON "ScheduleFailures" ("ScheduleId", "FailedUtc");
CREATE INDEX "IX_ScheduleFailures_JobId" ON "ScheduleFailures" ("JobId");
CREATE INDEX "IX_Jobs_Resource" ON "Jobs" ("Resource") WHERE "Resource" IS NOT NULL;
