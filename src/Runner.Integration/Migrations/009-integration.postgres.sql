-- Version 9 (integration module). Applied by --upgrade-platform after version 8. Transaction owned by the upgrade CLI.
CREATE TABLE "Integrations" (
    "Id" uuid NOT NULL,
    "Name" character varying(120) NOT NULL,
    "Version" integer NOT NULL,
    "DefinitionJson" text NOT NULL,
    "DefinitionHash" character varying(64) NOT NULL,
    "Enabled" boolean NOT NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Integrations" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX "IX_Integrations_Name_Version" ON "Integrations" ("Name", "Version");
CREATE TABLE "IntegrationStates" (
    "Name" character varying(120) NOT NULL,
    "Watermark" character varying(200) NULL,
    "WatermarkUpdatedUtc" timestamp with time zone NULL,
    "RunToken" uuid NULL,
    "RunLeaseUtc" timestamp with time zone NULL,
    "LastJobId" uuid NULL,
    "LastRowsRead" bigint NOT NULL,
    "LastRowsWritten" bigint NOT NULL,
    "LastFinishedUtc" timestamp with time zone NULL,
    CONSTRAINT "PK_IntegrationStates" PRIMARY KEY ("Name")
);
