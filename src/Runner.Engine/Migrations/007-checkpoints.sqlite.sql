-- Version 7. Applied by --upgrade-platform with all hosts stopped. Transaction owned by the upgrade CLI.
CREATE TABLE "Checkpoints" (
    "JobId" TEXT NOT NULL,
    "Key" TEXT NOT NULL,
    "ValueJson" TEXT NOT NULL,
    "LeaseToken" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    CONSTRAINT "PK_Checkpoints" PRIMARY KEY ("JobId", "Key")
);
