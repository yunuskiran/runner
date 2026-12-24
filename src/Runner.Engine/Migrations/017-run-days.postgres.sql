-- Version 17. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "ScheduleRuns" ADD COLUMN "Day" date NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Waiting" boolean NOT NULL DEFAULT FALSE;
CREATE TABLE "RunBaselines" (
    "ScheduleId" uuid NOT NULL,
    "JobId" uuid NOT NULL,
    "FinishedUtc" timestamp with time zone NOT NULL,
    "FactsJson" text NOT NULL,
    CONSTRAINT "PK_RunBaselines" PRIMARY KEY ("ScheduleId")
);
CREATE TABLE "RunDifferences" (
    "JobId" uuid NOT NULL,
    "ScheduleId" uuid NOT NULL,
    "FinishedUtc" timestamp with time zone NOT NULL,
    "SinceJobId" uuid NOT NULL,
    "SinceUtc" timestamp with time zone NOT NULL,
    "ItemsJson" text NOT NULL,
    CONSTRAINT "PK_RunDifferences" PRIMARY KEY ("JobId")
);
CREATE INDEX "IX_ScheduleRuns_Waiting_DueUtc" ON "ScheduleRuns" ("Waiting", "DueUtc");
CREATE INDEX "IX_RunDifferences_FinishedUtc" ON "RunDifferences" ("FinishedUtc");
