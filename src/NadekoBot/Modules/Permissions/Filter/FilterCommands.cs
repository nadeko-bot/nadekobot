#nullable disable
using NadekoBot.Modules.Permissions.Services;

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

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task FilterList()
        {
            var embed = CreateEmbed()
                        .WithOkColor()
                        .WithTitle("Server filter settings");

            var config = await _service.GetFilterSettings(ctx.Guild.Id);

            string GetEnabledEmoji(bool value)
                => value ? "\\🟢" : "\\🔴";

            async Task<string> GetChannelListAsync(IReadOnlyCollection<ulong> channels)
            {
                var toReturn = (await channels
                                      .Select(async cid =>
                                      {
                                          var ch = await ctx.Guild.GetChannelAsync(cid);
                                          return ch is null
                                              ? $"{cid} *missing*"
                                              : $"<#{cid}>";
                                      })
                                      .WhenAll())
                    .Join('\n');

                if (string.IsNullOrWhiteSpace(toReturn))
                    return GetText(strs.no_channel_found);

                return toReturn;
            }

            embed.AddField($"{GetEnabledEmoji(config.FilterLinksEnabled)} Filter Links",
                await GetChannelListAsync(config.FilterLinksChannels));

            embed.AddField($"{GetEnabledEmoji(config.FilterInvitesEnabled)} Filter Invites",
                await GetChannelListAsync(config.FilterInvitesChannels));

            await Response().Embed(embed).SendAsync();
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
                await WarnIfNoMessageContentAsync("srvrfilterinv");
            }
            else
            {
                await Response().Confirm(strs.invite_filter_server_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChnlFilterInv()
        {
            var channel = (ITextChannel)ctx.Channel;

            var enabled = await _service.ToggleChannelInviteFilteringAsync(channel.Guild.Id, channel.Id);

            if (enabled)
            {
                await Response().Confirm(strs.invite_filter_channel_on).SendAsync();
                await WarnIfNoMessageContentAsync("chnlfilterinv");
            }
            else
            {
                await Response().Confirm(strs.invite_filter_channel_off).SendAsync();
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
                await WarnIfNoMessageContentAsync("srvrfilterlin");
            }
            else
            {
                await Response().Confirm(strs.link_filter_server_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChnlFilterLin()
        {
            var channel = (ITextChannel)ctx.Channel;

            var enabled = await _service.ToggleChannelLinkFilteringAsync(channel.Guild.Id, channel.Id);

            if (enabled)
            {
                await Response().Confirm(strs.link_filter_channel_on).SendAsync();
                await WarnIfNoMessageContentAsync("chnlfilterlin");
            }
            else
            {
                await Response().Confirm(strs.link_filter_channel_off).SendAsync();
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
                await WarnIfNoMessageContentAsync("srvrfilterwords");
            }
            else
            {
                await Response().Confirm(strs.word_filter_server_off).SendAsync();
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChnlFilterWords()
        {
            var channel = (ITextChannel)ctx.Channel;

            var enabled = await _service.ToggleChannelWordFilteringAsync(channel.Guild.Id, channel.Id);

            if (enabled)
            {
                await Response().Confirm(strs.word_filter_channel_on).SendAsync();
                await WarnIfNoMessageContentAsync("chnlfilterwords");
            }
            else
            {
                await Response().Confirm(strs.word_filter_channel_off).SendAsync();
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
