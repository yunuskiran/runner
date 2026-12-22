-- Version 12 (flows module). Applied by --upgrade-platform after version 11. Transaction owned by the upgrade CLI.
CREATE TABLE "FlowSignals" (
    "Id" TEXT NOT NULL,
    "JobId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "PayloadJson" TEXT NOT NULL,
    "By" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_FlowSignals" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_FlowSignals_Jobs_JobId" FOREIGN KEY ("JobId") REFERENCES "Jobs" ("Id") ON DELETE CASCADE
);
CREATE UNIQUE INDEX "IX_FlowSignals_JobId_Name" ON "FlowSignals" ("JobId", "Name");
