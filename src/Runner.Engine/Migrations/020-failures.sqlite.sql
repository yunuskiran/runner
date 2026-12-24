-- Version 20. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Jobs" ADD COLUMN "Resource" TEXT NULL;
ALTER TABLE "Schedules" ADD COLUMN "Resource" TEXT NULL;
CREATE TABLE "SharedResources" (
    "Name" TEXT NOT NULL,
    "Claims" INTEGER NOT NULL,
    CONSTRAINT "PK_SharedResources" PRIMARY KEY ("Name")
);
CREATE TABLE "ScheduleFailures" (
    "Id" TEXT NOT NULL,
    "ScheduleId" TEXT NOT NULL,
    "JobId" TEXT NOT NULL,
    "ErrorCode" TEXT NOT NULL,
    "Fingerprint" TEXT NOT NULL,
    "FailedUtc" TEXT NOT NULL,
    "Solution" TEXT NULL,
    "SolvedBy" TEXT NULL,
    "SolvedUtc" TEXT NULL,
    CONSTRAINT "PK_ScheduleFailures" PRIMARY KEY ("Id")
);
CREATE INDEX "IX_ScheduleFailures_ScheduleId_FailedUtc" ON "ScheduleFailures" ("ScheduleId", "FailedUtc");
CREATE INDEX "IX_ScheduleFailures_JobId" ON "ScheduleFailures" ("JobId");
CREATE INDEX "IX_Jobs_Resource" ON "Jobs" ("Resource") WHERE "Resource" IS NOT NULL;
