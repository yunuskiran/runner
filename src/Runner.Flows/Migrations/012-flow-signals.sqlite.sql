-- Version 12 (flows module). Applied by --upgrade-platform after module version 11. Transaction owned by the upgrade CLI.
CREATE TABLE "FlowSignals" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_FlowSignals" PRIMARY KEY,
    "JobId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "PayloadJson" TEXT NOT NULL,
    "By" TEXT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "FK_FlowSignals_Jobs_JobId" FOREIGN KEY ("JobId") REFERENCES "Jobs" ("Id") ON DELETE CASCADE
);
CREATE UNIQUE INDEX "IX_FlowSignals_JobId_Name" ON "FlowSignals" ("JobId", "Name");
