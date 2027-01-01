BEGIN TRANSACTION;
CREATE TABLE "LinkFixHiddenEmbedGuild" (
    "GuildId" INTEGER NOT NULL CONSTRAINT "PK_LinkFixHiddenEmbedGuild" PRIMARY KEY
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261225152506_linkfix-settings', '9.0.1');

COMMIT;

