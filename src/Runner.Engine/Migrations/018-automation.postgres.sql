-- Version 18. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "OnSuccessId" uuid NULL;
ALTER TABLE "Schedules" ADD COLUMN "OnFailureId" uuid NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Cause" character varying(16) NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "CauseId" uuid NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "InputFile" text NULL;
ALTER TABLE "AlertRoutes" ADD COLUMN "NextSummaryUtc" timestamp with time zone NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Follow" boolean NOT NULL DEFAULT FALSE;
CREATE TABLE "MaintenanceWindows" (
    "Id" uuid NOT NULL,
    "FromUtc" timestamp with time zone NOT NULL,
    "ToUtc" timestamp with time zone NOT NULL,
    "Note" character varying(200) NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_MaintenanceWindows" PRIMARY KEY ("Id")
);
CREATE TABLE "FileTriggers" (
    "Id" uuid NOT NULL,
    "ScheduleId" uuid NOT NULL,
    "Folder" text NOT NULL,
    "Pattern" text NOT NULL,
    "SettleSeconds" integer NOT NULL,
    "IncludeExisting" boolean NOT NULL,
    "Enabled" boolean NOT NULL,
    "Ready" boolean NOT NULL,
    "Revision" integer NOT NULL,
    "LastFileUtc" timestamp with time zone NULL,
    "Problem" text NULL,
    CONSTRAINT "PK_FileTriggers" PRIMARY KEY ("Id")
);
CREATE TABLE "FileArrivals" (
    "TriggerId" uuid NOT NULL,
    "Name" character varying(255) NOT NULL,
    "Length" bigint NOT NULL,
    "WrittenUtc" timestamp with time zone NOT NULL,
    "ChangedUtc" timestamp with time zone NOT NULL,
    "Handled" boolean NOT NULL,
    "GoneUtc" timestamp with time zone NULL,
    CONSTRAINT "PK_FileArrivals" PRIMARY KEY ("TriggerId", "Name")
);
CREATE INDEX "IX_ScheduleRuns_Follow_DueUtc" ON "ScheduleRuns" ("Follow", "DueUtc");
CREATE INDEX "IX_MaintenanceWindows_ToUtc" ON "MaintenanceWindows" ("ToUtc");
CREATE INDEX "IX_FileTriggers_ScheduleId" ON "FileTriggers" ("ScheduleId");
