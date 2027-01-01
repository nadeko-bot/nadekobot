---
title: Run NadekoBot on Fluxer
description: Run your self-hosted NadekoBot on Fluxer, alone or together with Discord. One bot and one database serve both platforms, and members can link their two accounts.
---

# Run NadekoBot on Fluxer

[Fluxer](https://fluxer.com/) is an open source chat platform with servers, channels and roles, like Discord. A self-hosted NadekoBot can run on Discord, on Fluxer, or on both at the same time. Both platforms use one program, one database and the same settings.

This page is for the owner of a self-hosted bot.

## Before you start

- Install NadekoBot 7.16.0 or later. Use the [Desktop](desktop-guide.md), [CLI](cli-guide.md), [Docker](docker-guide.md) or [source](source-guide.md) guide.
- Make a backup of the `data` folder. An older version of the bot can delete the reminders of your Fluxer members. If you go back to an older version, use this backup.
- Make a Fluxer account and confirm its email address.

## Create the Fluxer bot

1. Log in at [fluxer.com](https://fluxer.com/).
2. Open **User Settings** > **Applications**.
3. Create an application and type a name for the bot.
4. If the application has no bot, add one.
5. Click **Regenerate** next to the bot token and copy the token.
6. If your servers require two-factor authentication for moderators, turn it on for your own Fluxer account. Without it, Fluxer does not let the bot ban, kick, mute, change roles or delete messages there.

!!! warning "Keep the token secret"
    The token is the password of your bot. A person with the token can control the bot. If someone sees your token, click **Regenerate** again and put the new token in `creds.yml`.

## Invite the bot to your Fluxer server

1. The application ID is the first part of the token, before the dot. Replace `YOUR_APPLICATION_ID` in this link with it:

    ```
    https://fluxer.com/oauth2/authorize?client_id=YOUR_APPLICATION_ID&scope=bot&permissions=66186303
    ```

2. Open the link, select your server and confirm.
3. Open the role settings of the server. Move the role of the bot above the roles that it gives or moderates.

For `.emojiadd` and `.stickeradd`, also give the role of the bot the permission to create emojis and stickers.

## Add the token to the bot

1. Stop the bot.
2. Open `data/creds.yml` and fill in the `fluxer` section. If the section is missing, start the new version one time and stop it again.

    ```yaml
    fluxer:
      token: 'YOUR_FLUXER_TOKEN'
      ownerIds: []
      url: https://fluxer.com
    ```

3. For a bot on both platforms, keep your Discord token in the `token` field at the top. For a bot on Fluxer only, leave that field empty.
4. Start the bot.

With Docker, you can put the token in the environment variable `bot_fluxer__token` and leave `creds.yml` as it is.

The log lines of the Fluxer side have the label `#fluxer`. The bot is ready when the log shows `#fluxer | Shard 1 ready`. If the bot runs only on Fluxer, the log shows `Shard 0 ready`.

On the first start, the bot adds the owner of the Fluxer application to `fluxer.ownerIds`. The two owner lists are separate. An owner on Discord is not an owner on Fluxer, also after the accounts are linked.

If the token is wrong, the log shows an error with `Check the Fluxer token in creds.yml`, and the Discord side continues. Correct the token and restart the bot.

### Use your own Fluxer server

Put the address of your Fluxer server in `url`. The address must start with `https://`, except for a server on the same computer.

Do not change `url` later. The database keeps the IDs of that server, and the same IDs belong to other people on another server. If the address changes, the bot does not start on Fluxer.

The bot does not download pictures of members from private addresses. If your Fluxer server has a private address, `.xp` does not show avatars and `.say` cannot send files.

## Link a Discord account and a Fluxer account

A member can use `.link` to link two accounts. After that, both accounts share one wallet, one XP total, one waifu profile and one fish collection.

1. On one platform, type `.link` in a server. The bot sends a code in a DM.
2. On the other platform, send `.link` and the code to the bot in a DM. The code works one time, in the next 10 minutes.
3. Read the names of the two accounts. Then confirm.

| Data | Result |
|---|---|
| Currency, bank balance and XP | The bot adds both amounts together |
| Reminders, to-dos, fish and the data of one server | The data moves to the Discord account |
| Things that can exist only one time, for example a waifu profile | The Discord account keeps its own |

A member can link each account one time and cannot undo it. If one of the two accounts is banned from a club of the other one, the link ends that ban.

A link is not a secret. A person who knows one of the two accounts can find the other one through the bot.

## Differences on Fluxer

Fluxer has no buttons, menus or forms for bots. The bot uses these replacements:

- **Lists:** click the arrow reactions under the message. Only the member who used the command can turn the pages.
- **Confirmations:** type `yes` or `no` in 30 seconds.
- **`.notify`:** type `.notify 3` to change one notification, or `.notify all disable`.
- **`.starboard`:** type the setting and its value, for example `.starboard threshold 5`.

These features work only on Discord:

| Feature | Reason |
|---|---|
| Music | Fluxer is changing its voice system |
| `.blackjack` and button roles | They need buttons |
| Stream role, game voice channels, `.whosplaying`, `.setstream` | Fluxer has no activity status for games and streams |
| `.log userpresence` | Fluxer does not tell bots who is online |
| Boost messages and `.emojiroles` | Fluxer does not have these features |
| `.vote`, `.donate` and patron commands | They need a Discord account |
| `.serverexport` | The file is for NadeKloud, which runs only on Discord |

The bot hides the commands that do not work from `.commands` and `.help` on Fluxer.

`.raffle` also picks members who are offline.

The bot can have its own bio and banner in a server only if the Fluxer site allows it. If not, `.setbio` and `.setbanner` show an error.

The invite filter blocks the invites of both platforms in a Fluxer server. In a Discord server, it blocks only Discord invites.

## Shared data

- Currency, leaderboards, clubs and the bot settings are shared. A command that resets all currency resets it on both platforms.
- Server settings are separate, because a Discord server and a Fluxer server are different servers.
- `.die` and `.restart` stop or restart the bot on both platforms.
- With a wrong Discord token, the jobs for the whole bot do not run, for example currency decay. Correct the token and restart the bot.

## Limits

- The Fluxer side needs about 150 MB more memory. A measurement on 2026-12-25 with one small server gave 130 to 146 MB.
- The bot runs on Fluxer with one connection. A bot that NadekoBot.Coordinator starts does not run on Fluxer.
- Fluxer lets a bot send 20 messages in 10 seconds in one channel. The bot waits up to 10 seconds for a free place. After that, the message fails.
- In a busy channel, the bot can send a list without arrows.
- After a start, the bot loads the member lists of servers with up to 10,000 members, the smallest servers first. The limit for all servers together is 100,000 members.
- In a larger server, the bot knows only the members who were active since the start. Use a mention or an ID there, not a name.
- The member lists need about 1.5 MB of memory for each 1,000 members.
- Fluxer takes role changes and deletes one after the other. After a big wave of joins or spam, the bot can need some minutes.
