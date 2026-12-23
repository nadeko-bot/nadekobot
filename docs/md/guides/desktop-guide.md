---
title: NadekoBot Desktop Guide (via Upeko)
description: Install and run your own NadekoBot with Upeko, the desktop app for Windows, Linux and macOS. Download the bot, add the token and start it.
---

# NadekoBot Desktop Guide (via Upeko)

Upeko is a desktop app which installs, starts and updates NadekoBot. Use it on your own computer. The bot is online only while Upeko runs.

## Before you start

- [Create a Discord bot](../creds-guide.md) and copy its token.
- Use one of these systems (64-bit):

--8<-- "md/snippets/supported-platforms.md"

## Install the bot

1. Download Upeko from the [latest release](https://github.com/nadeko-bot/upeko/releases/latest):

    | System | File |
    |---|---|
    | Windows | `upeko-win-x64.exe` (`upeko-win-arm64.exe` on ARM) |
    | macOS | `upeko-osx-arm64.app.zip` (Apple chip) or `upeko-osx-x64.app.zip` (Intel) |
    | Linux | `upeko-linux-x64` (`upeko-linux-arm64` on ARM) |

    On Linux, make the file executable before you start it: `chmod +x upeko-linux-x64`.

2. Start Upeko and click **Create Instance**.

    ![Upeko with no bots: the Create Instance button and the ffmpeg, yt-dlp and js status at the top](../assets/upeko-add-instance.png)

3. For music, look at the three tools at the top: **ffmpeg**, **yt-dlp** and **js** (Deno). A red dot means that the tool is missing.
4. Click the name of each missing tool to install it. The dot becomes green.

    !!! note "Linux"
        If the ffmpeg dot stays red, install ffmpeg with your package manager, for example `sudo apt install ffmpeg`. Then start Upeko again.

5. Click the new bot to open its page.

    ![The new bot in the Instances list with the status Not Downloaded](../assets/upeko-instance-list.png)

6. Click **Download & Install**. The download is about 90 MB. The installed bot needs about 490 MB of disk space.

    ![The bot page with the install path and the Download & Install button](../assets/upeko-download-install.png)

7. When the status is **Ready**, paste your token into **BOT TOKEN** on the bot page.
8. Click **Save**. Upeko writes the token to `creds.yml`, and you can click **Start**.

For other settings, for example `ownerIds`, click **creds.yml** in **Shortcuts**. The file opens in your text editor. If no app opens, click **Data Folder** and open `creds.yml` with a text editor.

If you change the token in `creds.yml` by hand, click **Back to Instances** and open the bot again. Upeko reads the token only when you open the bot page.

## Start the bot

Click **Start**. The bot comes online in your server after a few seconds.

**Data Folder** in **Shortcuts** opens the bot's `data` folder, which has the database and the config files.

!!! note "Windows"
    The [AI agent](../ai-agent/owner-setup.md) needs the [Microsoft Visual C++ Redistributable](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist). Install the x64 version (the ARM64 version on ARM) before you turn on the agent.

## Update the bot

Use Upeko 1.3.2 or later. Older versions can lose your data when an update or an import fails. The bottom right corner of the window shows your version. If it shows the button **Newer Version**, your Upeko is not the latest one. Upeko does not update itself:

1. Close Upeko with **Exit** in the menu of its tray icon.
2. Download the [latest release](https://github.com/nadeko-bot/upeko/releases/latest) and use the new file in place of the old one. Your bots stay in the list.

Then update the bot:

1. If the bot runs, click **Stop Instance**.
2. Click **Data Folder** in **Shortcuts**. Copy this `data` folder to a safe place outside the bot folder.
3. If the button on the bot page shows **Check Updates**, click it.
4. If a new version is available, click **Update**. Do not close Upeko during the update. A successful update keeps your `data` folder.
5. Click **Start**.

If an update fails in Upeko 1.3.1 or later, the bot keeps its old version and its data. Read the message. Free disk space, or close each program that has a bot file open. Then try again.

## If Upeko fails during an install or update

Do these steps in two cases:

- An install or an update failed in Upeko 1.3.0 or older.
- The bot starts without your old data, in any version of Upeko.

!!! danger "Do not try again"
    In these two cases, do not click **Download & Install**, **Download** or **Update** again before you do the steps. A second try can delete the only complete copy of your data.

If this is a new bot which has no data yet, you can try again. For all other bots, find out first if the failure changed your data:

1. Write down the **INSTALL PATH** from the bot page. If the bot runs, click **Stop Instance**.
2. Close Upeko with **Exit** in the menu of its tray icon. The close button of the window can leave Upeko running.
3. Open the bot folder and show hidden files. Look for a folder `.tmp-lib`, and for `NadekoBot.db` in the `data` folder.

**Your data is complete** if all of these are true:

- The failure happened in Upeko 1.1.6 or later.
- The bot folder has no `.tmp-lib` folder.
- The `data` folder has `NadekoBot.db`.
- You did not try again after the failure.
- The bot did not start without your old data.

Then do not copy or delete data. Free disk space, or close each program that has a bot file open. Install [Upeko 1.3.2 or later](#update-the-bot) and start it. Then update the bot again.

**If the failure happened in Upeko 1.1.5 or older, or you do not know the version,** these files do not show which copy is complete. If you made a safe copy just before the update, do the steps below with that copy, and do not use `rescue`. If you have no such copy, do not delete anything. Copy the bot folder and the `.old-` folder next to it to a safe place. Then ask in the [NadekoBot Discord server](https://discord.nadeko.bot/).

**In all other cases, put your data back:**

1. Open the folder that contains your bot folder. If it has a folder `.old-` with the name of your bot, rename that folder to `rescue`. On Linux and macOS, this folder is hidden.
2. If a `rescue` folder exists already, use the name `rescue-2`. Do not merge the two folders. Ask in the [NadekoBot Discord server](https://discord.nadeko.bot/) before you continue.
3. Find a complete copy of your data: the `rescue` folder, or the safe copy that you made. In `rescue`, the data is in `data` or in `system\data`. If you tried again after the failure, use the safe copy.
4. Make sure that this copy has `NadekoBot.db`. If no copy has it, stop here and ask in the Discord server.
5. Free disk space, or close each program that has a bot file open.
6. Install Upeko 1.3.2 or later and start it. Open the bot page. If the page shows **Download & Install** or **Update**, click it. If the bot runs after that, click **Stop Instance**.
7. In the `data` folder of the bot, delete `NadekoBot.db`, `NadekoBot.db-wal` and `NadekoBot.db-shm`, if they exist.
8. Copy the files and folders of the `data` folder in the complete copy into this `data` folder. Replace the files there. Do not copy the `lib` and `strings` folders. If `creds.yml` is next to `data` in the complete copy, copy it into this `data` folder too.
9. If the bot folder has a `.tmp-lib` folder, delete `data/lib`, if it exists. Then move `.tmp-lib` into `data` and rename it to `lib`.
10. Click **Back to Instances**, open the bot again, then click **Start**.

Keep the safe copy and the `rescue` folder until the bot runs with all your data.

## Next step

To keep the bot online all day, use the [CLI guide](cli-guide.md) or the [Docker guide](docker-guide.md) on a [Linux server](linux-server.md).
