-- Version 10 (scripting module). Creates the function registry when absent; databases upgraded through version 2 already have it.
CREATE TABLE "Functions" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "Name" character varying(120) NOT NULL,
    "Version" integer NOT NULL,
    "Source" text NOT NULL,
    "SourceHash" character varying(64) NOT NULL,
    "Enabled" boolean NOT NULL,
    "CreatedUtc" timestamp with time zone NOT NULL
);
CREATE UNIQUE INDEX "IX_Functions_Name_Version" ON "Functions" ("Name", "Version");
