#nullable disable
using NadekoBot.Modules.Permissions.Services;
using NadekoBot.Modules.Utility.AiAgent;

namespace NadekoBot.Modules.Permissions;

public partial class Permissions
{
    [Group]
    public partial class FilterCommands : NadekoModule<FilterService>
    {
        private readonly DbService _db;

        public FilterCommands(DbService db)
            => _db = db;

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public async Task FwClear()
        {
            await _service.ClearFilteredWords(ctx.Guild.Id);
            await Response().Confirm(strs.fw_cleared).SendAsync();
        }

        // An embed field holds at most 1,024 characters, and a channel mention takes about 22.
        private const int MAX_LISTED_CHANNELS = 20;
        private const int MAX_LISTED_UNDELETABLE = 10;

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task FilterList()
        {
            var embed = CreateEmbed()
                        .WithOkColor()
                        .WithTitle(GetText(strs.filter_list_title));

            var config = await _service.GetFilterSettings(ctx.Guild.Id);

            string GetEnabledEmoji(bool value)
                => value ? "\\🟢" : "\\🔴";

            List<string> CapLines(IEnumerable<string> lines, int count, int max)
            {
                var shown = lines.Take(max).ToList();
                if (count > max)
                    shown.Add(GetText(strs.filter_list_more(count - max)));

                return shown;
            }

            async Task<string> GetChannelListAsync(IReadOnlyCollection<ulong> channels)
            {
                if (channels.Count == 0)
                    return GetText(strs.no_channel_found);

                var names = await channels
                                  .Take(MAX_LISTED_CHANNELS)
                                  .Select(async cid =>
                                  {
                                      var ch = await ctx.Guild.GetChannelAsync(cid);
                                      return ch is null
                                          ? GetText(strs.filter_list_channel_missing(cid))
                                          : $"<#{cid}>";
                                  })
                                  .WhenAll();

                return CapLines(names, channels.Count, MAX_LISTED_CHANNELS).Join('\n');
            }

            embed.AddField($"{GetEnabledEmoji(config.FilterLinksEnabled)} {GetText(strs.filter_list_links)}",
                await GetChannelListAsync(config.FilterLinksChannels));

            embed.AddField($"{GetEnabledEmoji(config.FilterInvitesEnabled)} {GetText(strs.filter_list_invites)}",
                await GetChannelListAsync(config.FilterInvitesChannels));

            embed.AddField($"{GetEnabledEmoji(config.FilterWordsEnabled)} {GetText(strs.filter_list_words)}",
                GetText(strs.filter_list_word_count(config.FilteredWordCount))
                + "\n"
                + await GetChannelListAsync(config.FilterWordsChannels));

            var undeletable = FilterService.FindChannelsWithoutDelete((SocketGuild)ctx.Guild, config);
            if (undeletable.Count > 0)
            {
                var lines = CapLines(undeletable.Select(static id => $"<#{id}>"),
                    undeletable.Count,
                    MAX_LISTED_UNDELETABLE);
                lines.Add(GetText(strs.filter_list_cannot_delete_fix));
                embed.AddField(GetText(strs.filter_list_cannot_delete), lines.Join('\n'));
            }

            await Response().Embed(embed).SendAsync();
        }

        // The filters delete nothing without Manage Messages, so the admin learns it when a filter turns on.
        // Without a channel, it checks the whole server.
        private async Task WarnIfBotCannotDeleteAsync(ITextChannel channel = null)
        {
            if (((SocketGuild)ctx.Guild).CurrentUser is not { } bot)
                return;

            var canDelete = channel is null
                ? bot.GuildPermissions.ManageMessages
                : FilterService.PermissionsIn(bot, channel) is { ViewChannel: true, ManageMessages: true };

            if (canDelete)
                return;

            LocStr warning;
            if (channel is null)
                warning = strs.filter_bot_cannot_delete_server(Format.Code(prefix + "filterlist"));
            else if (channel.Id == ctx.Channel.Id)
                warning = strs.filter_bot_cannot_delete_channel;
            else
                warning = strs.filter_bot_cannot_delete_channel_in(channel.Mention);

            await Response().Pending(warning).SendAsync();
        }

        // Null when the member cannot write in the channel, because the permission checks cover only the current one.
        private async Task<ITextChannel> GetTargetAsync(ITextChannel channel)
        {
            if (channel is null)
                return (ITextChannel)ctx.Channel;

            var member = (IGuildUser)ctx.User;
            if (((SocketGuild)ctx.Guild).CurrentUser is { } bot
                && AgentPermissions.Access(member, bot, channel, ctx.Channel.Id) is not null
                && AgentPermissions.CanSend(member, channel))
                return channel;

            await Response().Error(strs.insuf_perms_u).SendAsync();
            return null;
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task SrvrFilterInv()
        {
            var channel = (ITextChannel)ctx.Channel;

            var enabled = await _service.ToggleServerInviteFilteringAsync(channel.Guild.Id);

            if (enabled)
            {
                await Response().Confirm(strs.invite_filter_server_on).SendAsync();
                await WarnIfBotCannotDeleteAsync();
                await WarnIfNoMessageContentAsync("srvrfilterinv");
            }
            else
            {
                await Response().Confirm(strs.invite_filter_server_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChnlFilterInv([Leftover] ITextChannel channel = null)
        {
            if (await GetTargetAsync(channel) is not { } target)
                return;

            var enabled = await _service.ToggleChannelInviteFilteringAsync(ctx.Guild.Id, target.Id);
            var isCurrent = target.Id == ctx.Channel.Id;

            if (enabled)
            {
                await Response()
                      .Confirm(isCurrent ? strs.invite_filter_channel_on : strs.invite_filter_channel_on_in(target.Mention))
                      .SendAsync();
                await WarnIfBotCannotDeleteAsync(target);
                await WarnIfNoMessageContentAsync("chnlfilterinv");
            }
            else
            {
                await Response()
                      .Confirm(isCurrent ? strs.invite_filter_channel_off : strs.invite_filter_channel_off_in(target.Mention))
                      .SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task SrvrFilterLin()
        {
            var channel = (ITextChannel)ctx.Channel;

            var enabled = await _service.ToggleServerLinkFilteringAsync(channel.Guild.Id);

            if (enabled)
            {
                await Response().Confirm(strs.link_filter_server_on).SendAsync();
                await WarnIfBotCannotDeleteAsync();
                await WarnIfNoMessageContentAsync("srvrfilterlin");
            }
            else
            {
                await Response().Confirm(strs.link_filter_server_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChnlFilterLin([Leftover] ITextChannel channel = null)
        {
            if (await GetTargetAsync(channel) is not { } target)
                return;

            var enabled = await _service.ToggleChannelLinkFilteringAsync(ctx.Guild.Id, target.Id);
            var isCurrent = target.Id == ctx.Channel.Id;

            if (enabled)
            {
                await Response()
                      .Confirm(isCurrent ? strs.link_filter_channel_on : strs.link_filter_channel_on_in(target.Mention))
                      .SendAsync();
                await WarnIfBotCannotDeleteAsync(target);
                await WarnIfNoMessageContentAsync("chnlfilterlin");
            }
            else
            {
                await Response()
                      .Confirm(isCurrent ? strs.link_filter_channel_off : strs.link_filter_channel_off_in(target.Mention))
                      .SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public async Task LinkAllow([Leftover] string domain)
        {
            var normalized = LinkHosts.NormalizeDomain(domain);
            if (normalized is null)
            {
                await Response().Error(strs.link_allow_invalid).SendAsync();
                return;
            }

            var result = await _service.ToggleAllowedLinkDomainAsync(ctx.Guild.Id, normalized);
            switch (result)
            {
                case LinkAllowResult.Added:
                    await Response().Confirm(strs.link_allow_added(Format.Code(normalized))).SendAsync();
                    break;
                case LinkAllowResult.Removed:
                    await Response().Confirm(strs.link_allow_removed(Format.Code(normalized))).SendAsync();
                    break;
                default:
                    await Response().Error(strs.link_allow_limit(FilterService.MAX_ALLOWED_DOMAINS)).SendAsync();
                    break;
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task LinkAllowList(int page = 1)
        {
            if (--page < 0)
                return;

            var domains = await _service.GetAllowedLinkDomainsAsync(ctx.Guild.Id);
            if (domains.Count == 0)
            {
                await Response().Confirm(strs.link_allow_none).SendAsync();
                return;
            }

            await Response()
                  .Paginated()
                  .Items(domains)
                  .PageSize(15)
                  .CurrentPage(page)
                  .Page((items, _) => CreateEmbed()
                                      .WithOkColor()
                                      .WithTitle(GetText(strs.link_allow_list))
                                      .WithDescription(string.Join('\n', items.Select(static d => Format.Code(d)))))
                  .SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.Administrator)]
        public async Task LinkAllowClear()
        {
            await _service.ClearAllowedLinkDomainsAsync(ctx.Guild.Id);
            await Response().Confirm(strs.link_allow_cleared).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task SrvrFilterWords()
        {
            var channel = (ITextChannel)ctx.Channel;

            var enabled = await _service.ToggleServerWordFilteringAsync(channel.Guild.Id);

            if (enabled)
            {
                await Response().Confirm(strs.word_filter_server_on).SendAsync();
                await WarnIfBotCannotDeleteAsync();
                await WarnIfNoMessageContentAsync("srvrfilterwords");
            }
            else
            {
                await Response().Confirm(strs.word_filter_server_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChnlFilterWords([Leftover] ITextChannel channel = null)
        {
            if (await GetTargetAsync(channel) is not { } target)
                return;

            var enabled = await _service.ToggleChannelWordFilteringAsync(ctx.Guild.Id, target.Id);
            var isCurrent = target.Id == ctx.Channel.Id;

            if (enabled)
            {
                await Response()
                      .Confirm(isCurrent ? strs.word_filter_channel_on : strs.word_filter_channel_on_in(target.Mention))
                      .SendAsync();
                await WarnIfBotCannotDeleteAsync(target);
                await WarnIfNoMessageContentAsync("chnlfilterwords");
            }
            else
            {
                await Response()
                      .Confirm(isCurrent ? strs.word_filter_channel_off : strs.word_filter_channel_off_in(target.Mention))
                      .SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task FilterWord([Leftover] string word)
        {
            if (string.IsNullOrWhiteSpace(word))
                return;

            word = word.Trim();
            var result = await _service.ToggleFilteredWordAsync(ctx.Guild.Id, word);

            switch (result)
            {
                case FilterWordResult.Added:
                    await Response().Confirm(strs.filter_word_add(Format.Code(word))).SendAsync();
                    break;
                case FilterWordResult.Removed:
                    await Response().Confirm(strs.filter_word_remove(Format.Code(word))).SendAsync();
                    break;
                case FilterWordResult.TooLong:
                    await Response().Error(strs.filter_word_too_long(FilteredWords.MAX_WORD_LENGTH)).SendAsync();
                    break;
                case FilterWordResult.InvalidWildcard:
                    await Response().Error(strs.filter_word_wildcard_invalid(FilteredWords.MIN_WILDCARD_LENGTH))
                        .SendAsync();
                    break;
                default:
                    await Response().Error(strs.filter_word_wildcard_limit(FilteredWords.MAX_WILDCARDS)).SendAsync();
                    break;
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task LstFilterWords(int page = 1)
        {
            page--;
            if (page < 0)
                return;

            var words = _service.GetFilteredWords(ctx.Guild.Id).All;
            if (words.Count == 0)
            {
                await Response().Confirm(strs.filter_word_none).SendAsync();
                return;
            }

            await Response()
                  .Paginated()
                  .Items(words)
                  .PageSize(10)
                  .CurrentPage(page)
                  .Page((items, _) => CreateEmbed()
                                      .WithTitle(GetText(strs.filter_word_list))
                                      .WithDescription(string.Join("\n", items.Select(static w => Format.Code(w))))
                                      .WithOkColor())
                  .SendAsync();
        }
    }
}
