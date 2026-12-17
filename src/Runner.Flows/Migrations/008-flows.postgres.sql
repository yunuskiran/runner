-- Version 8 (flows module). Applied by --upgrade-platform after core version 7. Transaction owned by the upgrade CLI.
CREATE TABLE "Flows" (
    "Id" uuid NOT NULL,
    "Name" character varying(120) NOT NULL,
    "Version" integer NOT NULL,
    "DefinitionJson" text NOT NULL,
    "DefinitionHash" character varying(64) NOT NULL,
    "Enabled" boolean NOT NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Flows" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX "IX_Flows_Name_Version" ON "Flows" ("Name", "Version");
