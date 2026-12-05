BEGIN TRANSACTION;
CREATE TABLE "UserTimezone" (
    "UserId" INTEGER NOT NULL CONSTRAINT "PK_UserTimezone" PRIMARY KEY,
    "TimeZoneId" TEXT NOT NULL
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261205082053_user-timezone', '9.0.1');

COMMIT;

