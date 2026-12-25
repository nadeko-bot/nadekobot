#nullable disable
using System.Globalization;
using System.Net;
using Microsoft.Data.Sqlite;
using NadekoBot.Modules.Administration.Services;
using NadekoBot.Modules.Utility.Services;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    [Group]
    public partial class RemindCommands : NadekoModule<RemindService>
    {
        public enum MeOrHere
        {
            Me,
            Here
        }

        public enum Server
        {
            Server = int.MinValue,
            Srvr = int.MinValue,
            Serv = int.MinValue,
            S = int.MinValue
        }

        private static readonly TimeSpan _promptLifetime = TimeSpan.FromSeconds(600);

        private readonly DbService _db;
        private readonly ITimezoneService _tz;
        private readonly IBotCache _cache;

        public RemindCommands(DbService db, ITimezoneService tz, IBotCache cache)
        {
            _db = db;
            _tz = tz;
            _cache = cache;
        }

        [Cmd]
        [Priority(1)]
        public async Task Remind(MeOrHere meorhere, [Leftover] string remindString)
        {
            if (!RemindService.TryParseRemindMessage(remindString, out var remindData))
            {
                await Response().Error(strs.remind_invalid).SendAsync();
                return;
            }

            // private reminders are delivered by user id, and a reminder in DMs is always private
            var isPrivate = meorhere == MeOrHere.Me || ctx.Guild is null;
            var target = isPrivate ? ctx.User.Id : ctx.Channel.Id;

            await RemindInternal(target, isPrivate, remindData);
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageMessages)]
        [Priority(0)]
        public async Task Remind(ITextChannel channel, [Leftover] string remindString)
        {
            var perms = ((IGuildUser)ctx.User).GetPermissions(channel);
            if (!perms.SendMessages || !perms.ViewChannel)
            {
                await Response().Error(strs.cant_read_or_send).SendAsync();
                return;
            }

            if (!RemindService.TryParseRemindMessage(remindString, out var remindData))
            {
                await Response().Error(strs.remind_invalid).SendAsync();
                return;
            }

            await RemindInternal(channel.Id, false, remindData);
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [Priority(0)]
        public Task RemindList(Server _, int page = 1)
            => RemindListInternal(page, ctx.Guild.Id);

        [Cmd]
        [Priority(1)]
        public Task RemindList(int page = 1)
            => RemindListInternal(page, null);

        private async Task RemindListInternal(int page, ulong? guildId)
        {
            if (--page < 0)
                return;

            var embed = CreateEmbed()
                .WithOkColor()
                .WithTitle(GetText(guildId is not null
                    ? strs.reminder_server_list
                    : strs.reminder_list));

            List<Reminder> rems;
            if (guildId is { } gid)
                rems = await _service.GetServerReminders(page, gid);
            else
                rems = await _service.GetUserReminders(page, ctx.User.Id);


            if (rems.Count > 0)
            {
                var i = 0;
                foreach (var rem in rems)
                {
                    var when = rem.When;
                    embed.AddField(
                        $"#{++i + (page * 10)}",
                        $"""
                         `When:` {TimestampTag.FromDateTime(when, TimestampTagStyles.ShortDateTime)}
                         `Target:` {(rem.IsPrivate ? "DM" : "Channel")} [`{rem.ChannelId}`]
                         `Message:` {rem.Message?.TrimTo(50)}
                         """);
                }
            }
            else
            {
                embed.WithDescription(GetText(strs.reminders_none));
            }

            embed.AddPaginatedFooter(page + 1, null);
            await Response().Embed(embed).SendAsync();
        }


        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [Priority(0)]
        public Task RemindDelete(Server _, int index)
            => RemindDelete(index, true);

        [Cmd]
        [Priority(1)]
        public Task RemindDelete(int index)
            => RemindDelete(index, false);

        private async Task RemindDelete(int index, bool isServer)
        {
            if (--index < 0)
                return;

            Reminder rem = null;
            await using (var uow = _db.GetDbContext())
            {
                var rems = isServer
                    ? uow.Set<Reminder>().RemindersForServer(ctx.Guild.Id, index / 10).ToList()
                    : uow.Set<Reminder>().RemindersFor(ctx.User.Id, index / 10).ToList();

                var pageIndex = index % 10;
                if (rems.Count > pageIndex)
                {
                    rem = rems[pageIndex];
                    uow.Set<Reminder>().Remove(rem);
                    uow.SaveChanges();
                }
            }

            if (rem is null)
                await Response().Error(strs.reminder_not_exist).SendAsync();
            else
                await Response().Confirm(strs.reminder_deleted(index + 1)).SendAsync();
        }

        private async Task RemindInternal(ulong targetId, bool isPrivate, RemindService.RemindObject data)
        {
            var message = data.What;
            if (ctx.Guild is not null)
            {
                var perms = ((IGuildUser)ctx.User).GetPermissions((IGuildChannel)ctx.Channel);
                if (!perms.MentionEveryone)
                    message = message.SanitizeTemplateMentions();
            }

            (LocStr? Error, EmbedBuilder Ok) result;
            if (data.Local is { } local)
            {
                // a clock time is always in the zone of the author, also for a reminder in a channel
                var zone = await _tz.GetUserTimeZoneAsync(ctx.User.Id);
                if (zone is null)
                {
                    await PromptZoneAsync(targetId, isPrivate, local, message);
                    return;
                }

                result = await CreateLocalReminderAsync(targetId, isPrivate, local, message, zone);
            }
            else if (data.Time > RemindService.MaxRemindTime)
            {
                result = (strs.remind_too_long, null);
            }
            else
            {
                result = await CreateReminderAsync(targetId, isPrivate, DateTime.UtcNow + data.Time, message, null);
            }

            if (result.Error is { } error)
                await Response().Error(error).SendAsync();
            else
                await Response().Embed(result.Ok).SendAsync();
        }

        private async Task<(LocStr? Error, EmbedBuilder Ok)> CreateLocalReminderAsync(
            ulong targetId,
            bool isPrivate,
            LocalRemindTime local,
            string message,
            TimeZoneInfo zone)
        {
            var error = RemindService.ResolveLocalTime(local, zone, DateTime.UtcNow, out var whenUtc);
            return error switch
            {
                RemindTimeError.None => await CreateReminderAsync(targetId, isPrivate, whenUtc, message, zone),
                RemindTimeError.InvalidTime => (strs.remind_time_invalid(zone.Id), null),
                RemindTimeError.InvalidDate => (strs.remind_date_invalid, null),
                RemindTimeError.Passed => (strs.remind_time_passed, null),
                _ => (strs.remind_too_long, null)
            };
        }

        private async Task<(LocStr? Error, EmbedBuilder Ok)> CreateReminderAsync(
            ulong targetId,
            bool isPrivate,
            DateTime whenUtc,
            string message,
            TimeZoneInfo zone)
        {
            if (!await _service.AddReminderAsync(ctx.User.Id,
                    targetId,
                    ctx.Guild?.Id,
                    isPrivate,
                    whenUtc,
                    message,
                    ReminderType.User))
            {
                return (strs.reminder_limit(RemindService.MAX_REMINDERS_PER_USER,
                    RemindService.MAX_REMINDERS_PER_SERVER), null);
            }

            var eb = CreateEmbed()
                .WithOkColor()
                .WithAuthor(ctx.User)
                .WithTitle(GetText(strs.reminder_created))
                .AddField(GetText(strs.who_where), !isPrivate ? $"<#{targetId}>" : ctx.User.Username, true);

            if (zone is null)
            {
                eb.AddField(GetText(strs.when), TimestampTag.FromDateTime(whenUtc, TimestampTagStyles.Relative), true)
                    .AddField(GetText(strs.date2),
                        TimestampTag.FromDateTime(whenUtc, TimestampTagStyles.ShortDateTime),
                        true);
            }
            else
            {
                eb.AddField(GetText(strs.when),
                        $"{TimestampTag.FromDateTime(whenUtc, TimestampTagStyles.LongDateTime)} ({TimestampTag.FromDateTime(whenUtc, TimestampTagStyles.Relative)})",
                        true)
                    .AddField(GetText(strs.remind_timezone), zone.Id, true);
            }

            return (null, eb.WithDescription(message));
        }

        // One message with the server zone (if the server has one) and a list of common zones.
        // A pick saves the zone of the author and creates the reminder.
        private async Task PromptZoneAsync(ulong targetId, bool isPrivate, LocalRemindTime local, string message)
        {
            var now = DateTime.UtcNow;
            var interactions = new List<NadekoInteractionBase>(2);

            if (_tz.GetGuildTimeZone(ctx.Guild?.Id) is { } serverZone)
            {
                var button = new ButtonBuilder()
                    .WithCustomId("remind:tz:server")
                    .WithLabel(GetText(strs.remind_tz_use_server(serverZone.Id)).TrimTo(80))
                    .WithStyle(ButtonStyle.Primary);

                interactions.Add(_inter.Create(ctx.User.Id,
                    button,
                    smc => OnZonePickedAsync(smc, serverZone),
                    clearAfter: false));
            }

            var zones = RemindService.PromptZones;
            if (zones.Count > 0)
            {
                var menu = new SelectMenuBuilder()
                    .WithCustomId("remind:tz:pick")
                    .WithPlaceholder(GetText(strs.remind_tz_placeholder).TrimTo(150))
                    .WithMinValues(1)
                    .WithMaxValues(1);

                foreach (var pz in zones)
                {
                    var localNow = TimeZoneInfo.ConvertTimeFromUtc(now, pz.Zone)
                        .ToString("HH:mm", CultureInfo.InvariantCulture);

                    menu.AddOption(
                        $"{GuildTimezoneService.FormatUtcOffset(pz.Zone.GetUtcOffset(now))} {pz.Zone.Id}".TrimTo(100),
                        pz.Zone.Id,
                        GetText(strs.remind_tz_option(pz.Cities, localNow)).TrimTo(100));
                }

                interactions.Add(_inter.Create(ctx.User.Id,
                    menu,
                    smc =>
                    {
                        var id = smc.Data.Values?.FirstOrDefault();
                        var picked = zones.FirstOrDefault(z => string.Equals(z.Zone.Id, id, StringComparison.Ordinal));
                        return picked is null
                            ? smc.DeferAsync()
                            : OnZonePickedAsync(smc, picked.Zone);
                    },
                    clearAfter: false));
            }

            if (!HasButtons)
            {
                await Response().Pending(strs.remind_tz_typed(prefix)).SendAsync();
                return;
            }

            // One open prompt for each member, on all shards. Each prompt holds a message and two handlers for 600 s.
            var slot = new TypedKey<bool>($"remind:tzprompt:{ctx.User.Id}");
            if (!await _cache.AddAsync(slot, true, _promptLifetime, overwrite: false))
            {
                await Response().Error(strs.remind_tz_prompt_open(prefix)).SendAsync();
                return;
            }

            try
            {
                var prompt = await Response()
                    .Pending(strs.remind_tz_prompt(prefix))
                    .Interactions(interactions.ToArray())
                    .SendAsync();

                // A pick removes the components with the interaction response, which is free.
                if (interactions.Count == 0 || interactions.Any(x => x.WasTriggered))
                    return;

                try
                {
                    await prompt.ModifyAsync(m => m.Components = new ComponentBuilder().Build());
                }
                catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    // the prompt or the channel is gone
                }
            }
            finally
            {
                await _cache.RemoveAsync(slot);
            }

            async Task OnZonePickedAsync(SocketMessageComponent smc, TimeZoneInfo zone)
            {
                await smc.DeferAsync();

                EmbedBuilder eb;
                try
                {
                    await _tz.SetUserTimeZoneAsync(ctx.User.Id, zone);

                    var (error, ok) = await CreateLocalReminderAsync(targetId, isPrivate, local, message, zone);
                    eb = ok ?? CreateEmbed().WithErrorColor().WithDescription(GetText(error!.Value));
                }
                catch (SqliteException ex)
                {
                    Log.Warning(ex, "Saving the time zone or the reminder of {UserId} failed", ctx.User.Id);
                    eb = CreateEmbed().WithErrorColor().WithDescription(GetText(strs.remind_tz_failed(prefix)));
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "The time zone pick of {UserId} failed", ctx.User.Id);
                    eb = CreateEmbed().WithErrorColor().WithDescription(GetText(strs.remind_tz_failed(prefix)));
                }

                try
                {
                    await smc.ModifyOriginalResponseAsync(m =>
                    {
                        m.Embed = eb.Build();
                        m.Components = new ComponentBuilder().Build();
                    });
                }
                catch (HttpException ex)
                {
                    Log.Warning(ex, "Editing the time zone prompt of {UserId} failed", ctx.User.Id);
                }
            }
        }
    }
}