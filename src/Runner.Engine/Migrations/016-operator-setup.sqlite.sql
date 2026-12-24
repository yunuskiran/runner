-- Version 16. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "OverlapPolicy" TEXT NOT NULL DEFAULT 'Allow';
ALTER TABLE "Schedules" ADD COLUMN "LastJobId" TEXT NULL;
ALTER TABLE "Schedules" ADD COLUMN "Rule" TEXT NULL;
ALTER TABLE "Schedules" ADD COLUMN "HolidayCalendar" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Overlapped" INTEGER NOT NULL DEFAULT 0;
ALTER TABLE "Alerts" ADD COLUMN "Routed" INTEGER NOT NULL DEFAULT 0;
CREATE TABLE "HolidayCalendars" (
    "Name" TEXT NOT NULL,
    "DaysOffJson" TEXT NOT NULL,
    "DatesJson" TEXT NOT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_HolidayCalendars" PRIMARY KEY ("Name")
);
CREATE TABLE "Connections" (
    "Kind" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "DefinitionJson" TEXT NOT NULL,
    "SecretsCipher" TEXT NULL,
    "Revision" INTEGER NOT NULL,
    "UpdatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_Connections" PRIMARY KEY ("Kind", "Name")
);
CREATE TABLE "AlertRoutes" (
    "Id" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "DefinitionJson" TEXT NOT NULL,
    "SecretCipher" TEXT NULL,
    "Enabled" INTEGER NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "Revision" INTEGER NOT NULL,
    CONSTRAINT "PK_AlertRoutes" PRIMARY KEY ("Id")
);
CREATE TABLE "AlertDeliveries" (
    "Id" TEXT NOT NULL,
    "AlertId" TEXT NOT NULL,
    "RouteId" TEXT NOT NULL,
    "GroupKey" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "State" TEXT NOT NULL,
    "Attempts" INTEGER NOT NULL,
    "NextUtc" TEXT NOT NULL,
    "Token" TEXT NULL,
    "LeaseUtc" TEXT NULL,
    "Similar" INTEGER NOT NULL,
    "Error" TEXT NULL,
    CONSTRAINT "PK_AlertDeliveries" PRIMARY KEY ("Id")
);
CREATE INDEX "IX_ScheduleRuns_JobId" ON "ScheduleRuns" ("JobId");
CREATE INDEX "IX_Alerts_Routed_CreatedUtc" ON "Alerts" ("Routed", "CreatedUtc");
CREATE UNIQUE INDEX "IX_AlertDeliveries_AlertId_RouteId" ON "AlertDeliveries" ("AlertId", "RouteId");
CREATE INDEX "IX_AlertDeliveries_State_NextUtc" ON "AlertDeliveries" ("State", "NextUtc");
CREATE INDEX "IX_AlertDeliveries_RouteId_GroupKey_CreatedUtc" ON "AlertDeliveries" ("RouteId", "GroupKey", "CreatedUtc");
CREATE INDEX "IX_AlertDeliveries_CreatedUtc" ON "AlertDeliveries" ("CreatedUtc");
