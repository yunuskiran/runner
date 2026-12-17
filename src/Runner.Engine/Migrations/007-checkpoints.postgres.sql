-- Version 7. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
CREATE TABLE "Checkpoints" (
    "JobId" uuid NOT NULL,
    "Key" character varying(400) NOT NULL,
    "ValueJson" text NOT NULL,
    "LeaseToken" uuid NOT NULL,
    "CreatedUtc" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Checkpoints" PRIMARY KEY ("JobId", "Key")
);
