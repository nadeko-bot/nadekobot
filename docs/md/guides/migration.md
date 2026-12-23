---
title: Migrate an old NadekoBot (v2 to v6)
description: Move a self-hosted NadekoBot from v2, v3, v4, v5 or v6 to the latest version. A bot on v3 or later keeps its database, config files and bot token.
---

# Migrate an old NadekoBot (v2 to v6)

This page shows how to update a self-hosted bot which runs an old version of NadekoBot. For a bot on v3 or later, you keep the settings, currency, XP and other data of your servers and members.

A v6 or 7.x bot keeps its data with the normal update steps. A v5.3.9 bot needs a new install, and you move your data into it. A bot older than v5.3.9 needs a 5.3.9 database first, because the latest bot cannot update an older database.

## Find your version

Type `.stats` in a channel where the bot can answer, or in a DM with the bot. The answer shows the version at the top, for example `NadekoBot v5.1.5`.

Do the steps in [Before you start](#before-you-start) first. Then go to the section for your version.

| Your version | Start here |
|---|---|
| v6 or any 7.x | [Update from v6 or 7.x](#update-from-v6-or-7x) |
| v5.3.9 | [Move your data to the latest version](#move-your-data-to-the-latest-version) |
| v3, v4 or v5 before 5.3.9 | [Update the database to 5.3.9](#update-the-database-to-539), then move your data |
| v2 | [Start a new bot](#start-a-new-bot-for-v2) |

## Before you start

If your v5 or older bot uses a PostgreSQL database, ask in the [NadekoBot Discord server](https://discord.nadeko.bot/) before you start. Such a bot has `type: postgresql` under `db` in `creds.yml`. The latest bot converts a PostgreSQL database to SQLite when it starts, but the conversion needs the PostgreSQL tables of v6 or later.

1. Stop the bot. In Discord, type `.die`. In Upeko, click **Stop Instance**. On a Linux server with systemd, type `sudo systemctl stop nadeko`. In Docker, type `docker stop nadeko`.
2. Open your `creds.yml`. If `botCache` is `Redis` or `redis`, change the value to `Memory`. Keep Redis only if `NadekoBot.Coordinator` starts more than one shard of your bot. The bot cannot start with Redis when no Redis server runs.
3. Copy the whole bot folder to a safe place outside the bot folder. The folder holds the bot program, the `data` folder and `creds.yml`. In Docker, copy the `data` folder and your `creds.yml`. Keep this safe copy until the new bot runs with all your data.
4. Open the `data` folder and find `NadekoBot.db`. If `NadekoBot.db-wal` and `NadekoBot.db-shm` are next to it, they are part of the database. Keep the three files together in every copy.

The [database guide](database.md) shows where `data` is for each install method. In a bot of the old Windows updater (NadekoBotUpdater), `data` and `creds.yml` are in the `system` folder of the bot.

!!! warning "Old Windows updater: do not start Upeko yet"
    The first start of Upeko deletes the old program of these bots. Make the safe copy first. If your bot is older than 5.3.9, also update the database to 5.3.9 first.

## Update from v6 or 7.x

Use the update steps of your install guide: [Desktop (Upeko)](desktop-guide.md), [CLI](cli-guide.md), [Docker](docker-guide.md) or [source](source-guide.md). A successful update keeps your `data` folder and `creds.yml`.

The bot updates the database when it starts. You need no other step.

If you use Upeko, install [Upeko 1.3.2 or later](desktop-guide.md#update-the-bot) before you update the bot. Older versions can lose your data when an update or an import fails.

## Update the database to 5.3.9

The latest bot can update a database of v5.3.9 or later. The database updates of v6 and later start from the tables of v5.3.9. If your bot is older than 5.3.9, run a 5.3.9 bot on your database once.

Use your old installer or updater to install 5.3.9, if it still works. Start the bot once, and stop it when it is online in your server. Then make a [second safe copy](#make-a-second-safe-copy).

If the old installer no longer works, run the 5.3.9 build once on a copy of your database:

1. Download the 5.3.9 build for your system from the [5.3.9 release page](https://gitlab.com/Kwoth/nadekobot/-/releases/5.3.9). Under **Other**, select the build file, for example `5.3.9-linux-x64-build.tar` or `5.3.9-windows-x64-build.zip`.
2. Extract the archive. The extracted folder, for example `nadekobot-linux-x64`, has the `NadekoBot` program, `creds_example.yml` and a `data` folder.
3. Copy your `creds.yml` next to the `NadekoBot` program. On Windows, the program is `NadekoBot.exe`.
4. Copy `NadekoBot.db` into the `data` folder of the 5.3.9 build. Copy `NadekoBot.db-wal` and `NadekoBot.db-shm` too, if they exist.
5. Start the bot from the extracted folder. On Windows, double-click `NadekoBot.exe`. On Linux and macOS, open a terminal in the folder and type `./NadekoBot`.
6. Wait until the bot is online in your server, then stop it with `Ctrl+C` or close the window. The bot updates the database to 5.3.9 before it goes online.
7. In the `data` folder of your old bot, delete `NadekoBot.db-wal` and `NadekoBot.db-shm`, if they exist. Replace `NadekoBot.db` there with the updated file. If the 5.3.9 build also has `NadekoBot.db-wal` and `NadekoBot.db-shm`, copy them too.

This works for v3, v4 and v5 bots. For a Docker bot, run the 5.3.9 build outside Docker, on the computer that holds the `data` folder.

### Make a second safe copy

Make a safe copy again, as in step 3 of [Before you start](#before-you-start). Keep the first copy too. Use the second copy as your safe copy in the next steps. The latest bot cannot update the older database in the first copy.

Then continue with [Move your data to the latest version](#move-your-data-to-the-latest-version).

## Move your data to the latest version

Install the latest NadekoBot, then move your database and config files from the old bot. The tabs below show the steps for each install method. The bot updates the database and the config files when it starts.

/// tab | Upeko

If Upeko never ran on this computer, it imports the bots of the old Windows updater when it starts. For each bot, it moves `system\creds.yml` and `system\data` into the `data` folder of the bot. Then it deletes the `system` folder, so the old updater cannot start the bot again.

If the old bot still runs, Upeko cannot move its data and shows a message. Close the old updater and its bots, then do the steps below. **Download & Install** tries the import again.

!!! warning "Use Upeko 1.3.2 or later"
    Make your safe copy, then install [Upeko 1.3.2 or later](desktop-guide.md#update-the-bot). Older versions can lose your data when an update or an import fails. If an update failed in an older version, or if the bot starts without your old data, do not try again. Do the steps in [If Upeko fails during an install or update](desktop-guide.md#if-upeko-fails-during-an-install-or-update) first.

**If Upeko lists your bot:**

1. Click the bot in the list. **INSTALL PATH** shows the bot folder.
2. Open that folder in your file manager. Make sure that its `data` folder has `NadekoBot.db` and `creds.yml`. If a file is missing, look for `NadekoBot.db` in `system\data`:
    - If it is there, close the old updater and its bots, then continue. The install imports the data.
    - If it is not there, do not install. Use the steps for a bot that Upeko does not list.
3. Make sure that the disk has enough free space. You need the space that Upeko shows, plus the size of your `data` folder.
4. Click **Download & Install** and wait until the status is **Ready**. Do not close Upeko during this step.
5. Click **Start**. The bot updates the database when it starts.

**If Upeko does not list your bot, or if a file is missing:**

1. Click **Add Instance**. If the list is empty, click **Create Instance**.
2. Click the new bot in the list, then click **Download & Install**. Do not start the bot yet.
3. Click **Data Folder** in **Shortcuts**.
4. Copy `creds.yml` from your safe copy into this `data` folder. Replace the file there.
5. Copy every file and folder of the `data` folder in your safe copy into this `data` folder. Replace the files there. Do not copy the `lib` and `strings` folders.
6. Click **Back to Instances**, open the bot again, then click **Start**. Upeko reads the token only when you open the bot page.

If you started the new bot before the copy, stop it. Delete `NadekoBot.db`, `NadekoBot.db-wal` and `NadekoBot.db-shm` in the new `data` folder, then do steps 4 to 6.

///

/// tab | CLI

1. Open a terminal in your home folder and start the installer: `bash n-install.sh`. The [CLI guide](cli-guide.md) has the download command.
2. Type `1` (**Install**) and install the latest version. Do not type `2` (**Run**) yet.
3. Move your files. The step depends on how you installed your old bot:
    - If the folder `nadekobot/output/data` exists, your old bot is a source install. Type `6` (**Migrate v5 from-source version**). It copies `nadekobot/output/data` to `nadeko/data` and keeps the new `data/lib`. Then copy `creds.yml`:

        ```sh
        cp nadekobot/output/creds.yml nadeko/data/creds.yml
        ```

        Item 6 does not copy `creds.yml`.
    - If the folder `nadekobot/output/data` does not exist, your old bot is a release install. The installer copied your old `data` folder into `nadeko/data`. Copy `creds.yml` from your backup to `nadeko/data/creds.yml`, or type `3` (**Add Token**).
4. Type `2` (**Run**). The bot updates the database when it starts.

///

/// tab | Docker

The Docker guide keeps the bot's files in one `data` folder on the server, for example `~/nadeko/data`. Keep this folder.

1. Stop the old container: `docker stop nadeko`.
2. Copy your `creds.yml` into the `data` folder. If your old `compose.yml` mounted `creds.yml` from another folder, copy that file to `data/creds.yml` instead.
3. Start the bot with the `compose.yml` from the [Docker guide](docker-guide.md), with your `data` folder as the volume: `docker compose up -d`.
4. The container copies its new default files into `data` and replaces the libraries in `data/lib`. The bot updates the database when it starts.

///

/// tab | Source

1. Download the latest source, as the [source guide](source-guide.md) shows. Stop before step 5.
2. Copy your old `creds.yml` to `src/NadekoBot/data/creds.yml`. Replace the file there.
3. Copy the files of your old `data` folder into `src/NadekoBot/data`. Do not copy the `lib` and `strings` folders.
4. Build and start the bot from `src/NadekoBot`: `dotnet run -c Release`. The bot updates the database when it starts.

///

## Start a new bot for v2

A bot on v2 has a database format which the latest bot cannot read. A new install is faster and easier than a migration.

1. Stop the old bot.
2. Follow the install guide for your system: [Desktop (Upeko)](desktop-guide.md), [CLI](cli-guide.md), [Docker](docker-guide.md) or [source](source-guide.md). The new bot creates a new database and new config files.
3. Invite the new bot to your servers. The settings, currency, XP and other data of the v2 bot do not come along.

To keep the data of the v2 bot, follow the [v3 migration guide](https://gitlab.com/Kwoth/nadekobot/-/blob/v3/docs/guides/migration-guide.md). Then continue with [Update the database to 5.3.9](#update-the-database-to-539).

## If the update fails

If you use Upeko, do not put the old bot folder back. Do the steps in [If Upeko fails during an install or update](desktop-guide.md#if-upeko-fails-during-an-install-or-update). If the bot still does not work, ask in the [NadekoBot Discord server](https://discord.nadeko.bot/).

For the other install methods:

1. Stop the new bot.
2. In the `data` folder of your old bot, delete `NadekoBot.db-wal` and `NadekoBot.db-shm`, if they exist.
3. Copy your old bot folder from [Before you start](#before-you-start) back into place. Replace the files there.
4. Ask in the [NadekoBot Discord server](https://discord.nadeko.bot/).

The team can update a SQLite `NadekoBot.db` from v3, v4 or v5 to the latest version for you. Send the database file only in a DM to a team member. Do not send it in a public channel, and never send `creds.yml`, because it holds your bot token.
