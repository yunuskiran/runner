-- Version 17. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "ScheduleRuns" ADD COLUMN "Day" TEXT NULL;
ALTER TABLE "ScheduleRuns" ADD COLUMN "Waiting" INTEGER NOT NULL DEFAULT 0;
CREATE TABLE "RunBaselines" (
    "ScheduleId" TEXT NOT NULL,
    "JobId" TEXT NOT NULL,
    "FinishedUtc" TEXT NOT NULL,
    "FactsJson" TEXT NOT NULL,
    CONSTRAINT "PK_RunBaselines" PRIMARY KEY ("ScheduleId")
);
CREATE TABLE "RunDifferences" (
    "JobId" TEXT NOT NULL,
    "ScheduleId" TEXT NOT NULL,
    "FinishedUtc" TEXT NOT NULL,
    "SinceJobId" TEXT NOT NULL,
    "SinceUtc" TEXT NOT NULL,
    "ItemsJson" TEXT NOT NULL,
    CONSTRAINT "PK_RunDifferences" PRIMARY KEY ("JobId")
);
CREATE INDEX "IX_ScheduleRuns_Waiting_DueUtc" ON "ScheduleRuns" ("Waiting", "DueUtc");
CREATE INDEX "IX_RunDifferences_FinishedUtc" ON "RunDifferences" ("FinishedUtc");
