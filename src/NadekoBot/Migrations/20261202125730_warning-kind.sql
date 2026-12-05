BEGIN TRANSACTION;
ALTER TABLE "Warnings" ADD "Kind" INTEGER NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261202125730_warning-kind', '9.0.1');

COMMIT;

