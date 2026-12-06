using System.Net;

namespace NadekoBot.Modules.Administration;

public partial class Administration
{
    [Group]
    public partial class TextChannelCommands(IDiscordPermOverrideService dpo) : NadekoModule<AdministrationService>
    {
        private const int MAX_TOPIC_LENGTH = 1024;
        private const int MAX_NAME_LENGTH = 100;

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task DelTxtChanl([Leftover] ITextChannel toDelete)
        {
            await toDelete.DeleteAsync(new RequestOptions()
            {
                AuditLogReason = $"Deleted by {ctx.User.Username}"
            });
            await Response().Confirm(strs.deltextchan(Format.Bold(toDelete.Name))).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task CreaTxtChanl([Leftover] string channelName)
        {
            var txtCh = await ctx.Guild.CreateTextChannelAsync(channelName);
            await Response().Confirm(strs.createtextchan(Format.Bold(txtCh.Name))).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task SetTopic([Leftover] string? topic = null)
        {
            var channel = (ITextChannel)ctx.Channel;
            topic ??= "";
            await channel.ModifyAsync(c => c.Topic = topic);
            await Response().Confirm(WithObsoleteNote(strs.set_topic, "cht")).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task SetChanlName([Leftover] string name)
        {
            var channel = (ITextChannel)ctx.Channel;
            await channel.ModifyAsync(c => c.Name = name);
            await Response().Confirm(WithObsoleteNote(strs.set_channel_name, "chn")).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task ChTopic(ITextChannel channel, [Leftover] string? topic = null)
        {
            // thread permissions come from the parent channel, so threads are refused before the permission check
            if (channel is IThreadChannel)
            {
                await Response().Error(strs.chtopic_bad_channel).SendAsync();
                return;
            }

            if (!await CanChangeAsync(channel, "chtopic"))
                return;

            // Discord.Net reads voice channels as text channels, but they have no topic
            if (channel is IVoiceChannel)
            {
                await Response().Error(strs.chtopic_bad_channel).SendAsync();
                return;
            }

            if (string.IsNullOrWhiteSpace(topic))
                topic = "";

            if (topic.Length > MAX_TOPIC_LENGTH)
            {
                await Response().Error(strs.chtopic_too_long(MAX_TOPIC_LENGTH)).SendAsync();
                return;
            }

            if (!await TryModifyAsync(channel, options => channel.ModifyAsync(c => c.Topic = topic, options)))
                return;

            await Response()
                .Confirm(topic.Length == 0
                    ? strs.chtopic_removed(channel.Mention)
                    : strs.chtopic_set(channel.Mention))
                .SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task ChName(IGuildChannel channel, [Leftover] string name)
        {
            // thread permissions come from the parent channel, so this command leaves threads out
            if (channel is IThreadChannel)
            {
                await Response().Error(strs.chname_bad_channel).SendAsync();
                return;
            }

            if (!await CanChangeAsync(channel, "chname"))
                return;

            name = name.Trim();
            if (name.Length > MAX_NAME_LENGTH)
            {
                await Response().Error(strs.chname_too_long(MAX_NAME_LENGTH)).SendAsync();
                return;
            }

            var oldName = channel.Name;
            if (!await TryModifyAsync(channel, options => channel.ModifyAsync(c => c.Name = name, options)))
                return;

            // a mention shows the name which Discord stored (it lowercases text channel names) and which channel changed
            var newName = channel is ICategoryChannel ? Format.Bold(name) : MentionUtils.MentionChannel(channel.Id);
            await Response().Confirm(strs.chname_set(Format.Bold(oldName), newName)).SendAsync();
        }

        private string WithObsoleteNote(LocStr done, string newCommand)
            => GetText(done) + "\n" + GetText(strs.channel_cmd_obsolete(Format.Code(prefix + newCommand)));

        // Checked in the cache first, because a 403 counts toward the invalid request limit.
        private async Task<bool> CanChangeAsync(IGuildChannel channel, string permKey)
        {
            var userPerms = ((IGuildUser)ctx.User).GetPermissions(channel);

            // a .dpo override lets members without Manage Channels run the command
            var overridden = dpo.TryGetOverrides(ctx.Guild.Id, permKey, out _);
            if (!userPerms.ViewChannel || (!overridden && !userPerms.ManageChannel))
            {
                await Response().Error(strs.insuf_perms_u).SendAsync();
                return false;
            }

            var bot = await ctx.Guild.GetCurrentUserAsync();
            var botPerms = bot.GetPermissions(channel);
            if (!botPerms.ViewChannel || !botPerms.ManageChannel)
            {
                await Response().Error(strs.insuf_perms_i).SendAsync();
                return false;
            }

            return true;
        }

        // Retry502 makes Discord.Net fail at once on a full bucket; Discord allows few name and topic changes for a channel.
        private async Task<bool> TryModifyAsync(IGuildChannel channel, Func<RequestOptions, Task> modify)
        {
            try
            {
                await modify(new RequestOptions
                {
                    RetryMode = RetryMode.Retry502,
                    AuditLogReason = $"Changed by {ctx.User.Username}"
                });
                return true;
            }
            catch (Exception ex) when (ex is RateLimitedException or TimeoutException
                                           || ex is HttpException { HttpCode: HttpStatusCode.TooManyRequests })
            {
                await Response().Error(strs.channel_change_ratelimited).SendAsync();
            }
            catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.Forbidden
                                           || ex.DiscordCode == DiscordErrorCode.MissingPermissions)
            {
                await Response().Error(strs.insuf_perms_i).SendAsync();
            }
            catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                Log.Warning(ex, "Discord refused a change of channel {ChannelId}", channel.Id);
                await Response().Error(strs.channel_change_refused).SendAsync();
            }

            return false;
        }
    }
}
