-- Version 14. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
ALTER TABLE "Schedules" ADD COLUMN "MaxAttempts" integer NOT NULL DEFAULT 5;
CREATE TABLE "Applications" (
    "Name" character varying(64) NOT NULL,
    "DefinitionJson" text NOT NULL,
    "Revision" integer NOT NULL,
    "UpdatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Applications" PRIMARY KEY ("Name")
);
