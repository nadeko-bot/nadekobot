#nullable disable
using NadekoBot.Common.TypeReaders.Models;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;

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
        [BotPerm(ChannelPerm.ManageMessages)]
        public Task ImageOnlyChannel()
            => OnlyChannelInternalAsync(OnlyChannelType.Image, null);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(ChannelPerm.ManageMessages)]
        public Task ImageOnlyChannel(OnlyChannelPunishment mode)
            => OnlyChannelInternalAsync(OnlyChannelType.Image, mode);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(ChannelPerm.ManageMessages)]
        public Task LinkOnlyChannel()
            => OnlyChannelInternalAsync(OnlyChannelType.Link, null);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(ChannelPerm.ManageMessages)]
        public Task LinkOnlyChannel(OnlyChannelPunishment mode)
            => OnlyChannelInternalAsync(OnlyChannelType.Link, mode);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        [BotPerm(ChannelPerm.ManageMessages)]
        public Task CommandOnlyChannel()
            => OnlyChannelInternalAsync(OnlyChannelType.Command, null);

        private async Task OnlyChannelInternalAsync(OnlyChannelType type, OnlyChannelPunishment? mode)
        {
            var current = somethingOnly.GetSetting(ctx.Guild.Id, ctx.Channel.Id);
            var turnsOff = mode is null && current?.Type == type;
            var punishment = type == OnlyChannelType.Command
                ? OnlyChannelPunishment.Delete
                : mode ?? current?.Punishment ?? OnlyChannelPunishment.Lock;

            if (!turnsOff && punishment == OnlyChannelPunishment.Lock)
            {
                // the lock is a member overwrite, which needs Manage Channels and Manage Permissions
                var botPerms = ((SocketGuild)ctx.Guild).CurrentUser.GetPermissions((IGuildChannel)ctx.Channel);
                if (!botPerms.ManageChannel || !botPerms.ManageRoles)
                {
                    await Response().Error(strs.onlych_lock_perms).SendAsync();
                    return;
                }
            }

            var isOn = await somethingOnly.ToggleAsync(ctx.Guild.Id, ctx.Channel.Id, type, mode);
            if (!isOn)
            {
                await Response()
                    .Pending(type switch
                    {
                        OnlyChannelType.Image => strs.imageonly_disable,
                        OnlyChannelType.Link => strs.linkonly_disable,
                        _ => strs.cmdonly_disable
                    })
                    .SendAsync();
                return;
            }

            if (type == OnlyChannelType.Command)
            {
                // a command-only channel has one mode, which the text names
                await Response().Confirm(strs.cmdonly_enable).SendAsync();
            }
            else
            {
                var enabled = GetText(type == OnlyChannelType.Image ? strs.imageonly_enable : strs.linkonly_enable);
                var modeText = GetText(punishment == OnlyChannelPunishment.Delete
                    ? strs.onlych_mode_delete
                    : strs.onlych_mode_lock);

                await Response().Confirm(enabled + "\n" + modeText).SendAsync();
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
