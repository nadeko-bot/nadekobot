BEGIN TRANSACTION;
CREATE TABLE "FluxerServer" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_FluxerServer" PRIMARY KEY,
    "Address" TEXT NOT NULL,
    "ApplicationId" INTEGER NOT NULL
);

CREATE TABLE "LinkedAccount" (
    "FluxerUserId" INTEGER NOT NULL CONSTRAINT "PK_LinkedAccount" PRIMARY KEY,
    "DiscordUserId" INTEGER NOT NULL,
    "DateAdded" TEXT NOT NULL,
    "IsSettled" INTEGER NOT NULL
);

CREATE UNIQUE INDEX "IX_LinkedAccount_DiscordUserId" ON "LinkedAccount" ("DiscordUserId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261225005948_linked-accounts', '9.0.1');

COMMIT;

