-- Version 16. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "OverlapPolicy" character varying(16) NOT NULL DEFAULT 'Allow';
ALTER TABLE "Schedules" ADD COLUMN "LastJobId" uuid NULL;
ALTER TABLE "Schedules" ADD COLUMN "Rule" text NULL;
ALTER TABLE "Schedules" ADD COLUMN "HolidayCalendar" character varying(64) NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Overlapped" boolean NOT NULL DEFAULT FALSE;
ALTER TABLE "Alerts" ADD COLUMN "Routed" boolean NOT NULL DEFAULT FALSE;
CREATE TABLE "HolidayCalendars" (
    "Name" character varying(64) NOT NULL,
    "DaysOffJson" text NOT NULL,
    "DatesJson" text NOT NULL,
    "UpdatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_HolidayCalendars" PRIMARY KEY ("Name")
);
CREATE TABLE "Connections" (
    "Kind" character varying(16) NOT NULL,
    "Name" character varying(64) NOT NULL,
    "DefinitionJson" text NOT NULL,
    "SecretsCipher" text NULL,
    "Revision" integer NOT NULL,
    "UpdatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Connections" PRIMARY KEY ("Kind", "Name")
);
CREATE TABLE "AlertRoutes" (
    "Id" uuid NOT NULL,
    "Name" character varying(120) NOT NULL,
    "DefinitionJson" text NOT NULL,
    "SecretCipher" text NULL,
    "Enabled" boolean NOT NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    "Revision" integer NOT NULL,
    CONSTRAINT "PK_AlertRoutes" PRIMARY KEY ("Id")
);
CREATE TABLE "AlertDeliveries" (
    "Id" uuid NOT NULL,
    "AlertId" uuid NOT NULL,
    "RouteId" uuid NOT NULL,
    "GroupKey" character varying(200) NOT NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    "State" character varying(16) NOT NULL,
    "Attempts" integer NOT NULL,
    "NextUtc" timestamp with time zone NOT NULL,
    "Token" uuid NULL,
    "LeaseUtc" timestamp with time zone NULL,
    "Similar" integer NOT NULL,
    "Error" text NULL,
    CONSTRAINT "PK_AlertDeliveries" PRIMARY KEY ("Id")
);
CREATE INDEX "IX_ScheduleRuns_JobId" ON "ScheduleRuns" ("JobId");
CREATE INDEX "IX_Alerts_Routed_CreatedUtc" ON "Alerts" ("Routed", "CreatedUtc");
CREATE UNIQUE INDEX "IX_AlertDeliveries_AlertId_RouteId" ON "AlertDeliveries" ("AlertId", "RouteId");
CREATE INDEX "IX_AlertDeliveries_State_NextUtc" ON "AlertDeliveries" ("State", "NextUtc");
CREATE INDEX "IX_AlertDeliveries_RouteId_GroupKey_CreatedUtc" ON "AlertDeliveries" ("RouteId", "GroupKey", "CreatedUtc");
CREATE INDEX "IX_AlertDeliveries_CreatedUtc" ON "AlertDeliveries" ("CreatedUtc");
