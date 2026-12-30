#nullable disable
using NadekoBot.Common.TypeReaders.Models;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;
using NadekoBot.Modules.Utility.AiAgent;

namespace NadekoBot.Modules.Administration;

public enum List
{
    List = 0,
    Ls = 0
}

public enum Server
{
    Server
}

public enum _Channel
{
    Channel,
    Ch,
    Chnl,
    Chan
}

public enum State
{
    Enable,
    Disable,
    Inherit
}

public partial class Administration
{
    [Group]
    public partial class ChannelModerationCommands(
        SomethingOnlyChannelService somethingOnly,
        AdministrationService adminService) : NadekoModule
    {
        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public Task ImageOnlyChannel()
            => OnlyChannelInternalAsync(OnlyChannelType.Image, null);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [Priority(1)]
        public Task ImageOnlyChannel(OnlyChannelPunishment mode)
            => OnlyChannelInternalAsync(OnlyChannelType.Image, mode);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public Task ImageOnlyChannel(ITextChannel channel, OnlyChannelPunishment? mode = null)
            => OnlyChannelInternalAsync(OnlyChannelType.Image, mode, channel);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public Task LinkOnlyChannel()
            => OnlyChannelInternalAsync(OnlyChannelType.Link, null);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [Priority(1)]
        public Task LinkOnlyChannel(OnlyChannelPunishment mode)
            => OnlyChannelInternalAsync(OnlyChannelType.Link, mode);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public Task LinkOnlyChannel(ITextChannel channel, OnlyChannelPunishment? mode = null)
            => OnlyChannelInternalAsync(OnlyChannelType.Link, mode, channel);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public Task CommandOnlyChannel([Leftover] ITextChannel channel = null)
            => OnlyChannelInternalAsync(OnlyChannelType.Command, null, channel);

        // [BotPerm] would check the current channel also when the member names another one.
        private async Task<bool> CheckTargetInternalAsync(ITextChannel target, bool isCurrent)
        {
            if (isCurrent)
            {
                var result = await new BotPermAttribute(ChannelPerm.ManageMessages)
                    .CheckPermissionsAsync(ctx, null, null);

                if (!result.IsSuccess)
                    await Response().Error(result.ErrorReason).SendAsync();

                return result.IsSuccess;
            }

            // the member must be able to write there, as if he ran the command in that channel
            var bot = ((SocketGuild)ctx.Guild).CurrentUser;
            var member = (IGuildUser)ctx.User;
            if (AgentPermissions.Access(member, bot, target, ctx.Channel.Id) is not { } access
                || !AgentPermissions.CanSend(member, target))
            {
                await Response().Error(strs.insuf_perms_u).SendAsync();
                return false;
            }

            if (!access.Bot.ViewChannel || !access.Bot.ManageMessages)
            {
                await Response().Error(strs.onlych_bot_perms_in(target.Mention)).SendAsync();
                return false;
            }

            return true;
        }

        private static LocStr GetToggleText(OnlyChannelType type, bool isOn, bool isCurrent, string mention)
            => (type, isOn) switch
            {
                (OnlyChannelType.Image, true) => isCurrent ? strs.imageonly_enable : strs.imageonly_enable_in(mention),
                (OnlyChannelType.Image, false) => isCurrent ? strs.imageonly_disable : strs.imageonly_disable_in(mention),
                (OnlyChannelType.Link, true) => isCurrent ? strs.linkonly_enable : strs.linkonly_enable_in(mention),
                (OnlyChannelType.Link, false) => isCurrent ? strs.linkonly_disable : strs.linkonly_disable_in(mention),
                (_, true) => isCurrent ? strs.cmdonly_enable : strs.cmdonly_enable_in(mention),
                (_, false) => isCurrent ? strs.cmdonly_disable : strs.cmdonly_disable_in(mention)
            };

        private async Task OnlyChannelInternalAsync(
            OnlyChannelType type,
            OnlyChannelPunishment? mode,
            ITextChannel channel = null)
        {
            var target = channel ?? (ITextChannel)ctx.Channel;
            var isCurrent = target.Id == ctx.Channel.Id;
            if (!await CheckTargetInternalAsync(target, isCurrent))
                return;

            var current = somethingOnly.GetSetting(ctx.Guild.Id, target.Id);
            var turnsOff = mode is null && current?.Type == type;
            var punishment = type == OnlyChannelType.Command
                ? OnlyChannelPunishment.Delete
                : mode ?? current?.Punishment ?? OnlyChannelPunishment.Lock;

            if (!turnsOff && punishment == OnlyChannelPunishment.Lock)
            {
                // a thread has no member overwrites, so the lock cannot work there
                if (target is IThreadChannel)
                {
                    await Response().Error(strs.onlych_lock_no_threads).SendAsync();
                    return;
                }

                // the lock is a member overwrite, which needs Manage Channels and Manage Permissions
                var botPerms = ((SocketGuild)ctx.Guild).CurrentUser.GetPermissions(target);
                if (!botPerms.ManageChannel || !botPerms.ManageRoles)
                {
                    await Response()
                        .Error(isCurrent ? strs.onlych_lock_perms : strs.onlych_lock_perms_in(target.Mention))
                        .SendAsync();
                    return;
                }
            }

            var isOn = await somethingOnly.ToggleAsync(ctx.Guild.Id, target.Id, type, mode);
            var toggleText = GetToggleText(type, isOn, isCurrent, target.Mention);
            if (!isOn)
            {
                await Response().Pending(toggleText).SendAsync();
                return;
            }

            if (type == OnlyChannelType.Command)
            {
                // a command-only channel has one mode, which the text names
                await Response().Confirm(toggleText).SendAsync();
            }
            else
            {
                var modeText = GetText(punishment == OnlyChannelPunishment.Delete
                    ? strs.onlych_mode_delete
                    : strs.onlych_mode_lock);

                await Response().Confirm(GetText(toggleText) + "\n" + modeText).SendAsync();
            }

            await WarnIfNoMessageContentAsync(type switch
            {
                OnlyChannelType.Image => "imageonlychannel",
                OnlyChannelType.Link => "linkonlychannel",
                _ => "commandonlychannel"
            });
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(ChannelPerm.ManageChannels)]
        [BotPerm(ChannelPerm.ManageChannels)]
        public async Task Slowmode(ParsedTimespan timespan = null)
        {
            var seconds = (int?)timespan?.Time.TotalSeconds ?? 0;
            if (timespan is not null && (timespan.Time < TimeSpan.FromSeconds(0) || timespan.Time > TimeSpan.FromHours(6)))
                return;

            await ((ITextChannel)ctx.Channel).ModifyAsync(tcp =>
            {
                tcp.SlowModeInterval = seconds;
            });

            await ctx.OkAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageChannels)]
        [BotPerm(GuildPerm.ManageChannels)]
        public async Task AgeRestrictToggle()
        {
            var channel = (ITextChannel)ctx.Channel;
            var isEnabled = channel.IsNsfw;

            await channel.ModifyAsync(c => c.IsNsfw = !isEnabled);

            if (isEnabled)
                await Response().Confirm(strs.nsfw_set_false).SendAsync();
            else
                await Response().Confirm(strs.nsfw_set_true).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(GuildPerm.ManageMessages)]
        [Priority(2)]
        public async Task Delmsgoncmd(List _)
        {
            var guild = (SocketGuild)ctx.Guild;
            var (enabled, channels) = await adminService.GetDelMsgOnCmdData(ctx.Guild.Id);

            var embed = CreateEmbed()
                .WithOkColor()
                .WithTitle(GetText(strs.server_delmsgoncmd))
                .WithDescription(enabled ? "✅" : "❌");

            var str = string.Join("\n",
                channels.Select(x =>
                {
                    var ch = guild.GetChannel(x.ChannelId)?.ToString() ?? x.ChannelId.ToString();
                    var prefixSign = x.State ? "✅ " : "❌ ";
                    return prefixSign + ch;
                }));

            if (string.IsNullOrWhiteSpace(str))
                str = "-";

            embed.AddField(GetText(strs.channel_delmsgoncmd), str);

            await Response().Embed(embed).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(GuildPerm.ManageMessages)]
        [Priority(1)]
        public async Task Delmsgoncmd(Server _ = Server.Server)
        {
            var enabled = await adminService.ToggleDelMsgOnCmd(ctx.Guild.Id);
            if (enabled)
            {
                await Response().Confirm(strs.delmsg_on).SendAsync();
            }
            else
            {
                await Response().Confirm(strs.delmsg_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(GuildPerm.ManageMessages)]
        [Priority(0)]
        public Task Delmsgoncmd(_Channel _, State s, ITextChannel ch)
            => Delmsgoncmd(_, s, ch.Id);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(GuildPerm.ManageMessages)]
        [Priority(1)]
        public async Task Delmsgoncmd(_Channel _, State s, ulong? chId = null)
        {
            var actualChId = chId ?? ctx.Channel.Id;
            await adminService.SetDelMsgOnCmdState(ctx.Guild.Id, actualChId, s);

            if (s == State.Disable)
                await Response().Confirm(strs.delmsg_channel_off).SendAsync();
            else if (s == State.Enable)
                await Response().Confirm(strs.delmsg_channel_on).SendAsync();
            else
                await Response().Confirm(strs.delmsg_channel_inherit).SendAsync();
        }
    }
}
