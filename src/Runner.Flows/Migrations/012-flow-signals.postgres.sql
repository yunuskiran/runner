-- Version 12 (flows module). Applied by --upgrade-platform after module version 11. Transaction owned by the upgrade CLI.
CREATE TABLE "FlowSignals" (
    "Id" uuid NOT NULL CONSTRAINT "PK_FlowSignals" PRIMARY KEY,
    "JobId" uuid NOT NULL,
    "Name" character varying(64) NOT NULL,
    "PayloadJson" text NOT NULL,
    "By" character varying(200) NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "FK_FlowSignals_Jobs_JobId" FOREIGN KEY ("JobId") REFERENCES "Jobs" ("Id") ON DELETE CASCADE
);
CREATE UNIQUE INDEX "IX_FlowSignals_JobId_Name" ON "FlowSignals" ("JobId", "Name");
