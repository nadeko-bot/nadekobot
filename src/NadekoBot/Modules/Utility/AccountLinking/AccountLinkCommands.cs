using System.Net;
using NadekoBot.Modules.Utility.AccountLinking;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    [Group]
    [BothPlatforms]
    public sealed class AccountLinkCommands(PlatformClients clients, ShardData shardData) : NadekoModule<AccountLinkService>
    {
        [Cmd]
        [Ratelimit(20)]
        [Priority(0)]
        public async Task Link()
        {
            if (await RefuseInternalAsync())
                return;

            var other = shardData.IsFluxer ? BotPlatform.Discord : BotPlatform.Fluxer;
            var code = await _service.CreateCodeAsync(ctx.User.Id, ctx.User.ToString()!);
            try
            {
                await Response()
                    .User(ctx.User)
                    // The answer goes into a DM, where the prefix of this server does not work.
                    .Confirm(strs.link_code_dm(other, clients.GetBot(other), $"{_cmdHandler.GetPrefix()}link {code}"))
                    .SendAsync();
            }
            catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
            {
                await _service.CancelCodeAsync(code);
                await Response().Error(strs.link_dm_failed).SendAsync();
                return;
            }

            if (ctx.Guild is not null)
                await Response().Confirm(strs.link_code_sent).SendAsync();
        }

        [Cmd]
        [Priority(1)]
        public async Task Link([Leftover] string code)
        {
            code = code.Trim().ToLowerInvariant();

            // Everybody in the channel can read it, and the first one who uses it gets the data of its owner.
            if (ctx.Guild is not null && clients.HasBoth)
            {
                await _service.CancelCodeAsync(code);
                await Response().Error(strs.link_code_public).SendAsync();
                return;
            }

            if (await RefuseInternalAsync())
                return;

            var (status, found) = await _service.TakeCodeAsync(ctx.User.Id, code);
            if (found is null)
            {
                await Response()
                    .Error(status switch
                    {
                        LinkCodeStatus.TooManyTries => strs.link_too_many_tries,
                        LinkCodeStatus.SamePlatform => strs.link_same_platform,
                        _ => strs.link_code_wrong
                    })
                    .SendAsync();
                return;
            }

            var here = new LinkCode(ctx.User.Id, ctx.User.ToString()!);
            var (fluxer, discord) = shardData.IsFluxer ? (here, found) : (found, here);
            var data = await _service.GetDataAsync(fluxer.UserId);
            var embed = CreateEmbed()
                .WithTitle(GetText(strs.link_confirm_title))
                .WithDescription(GetText(strs.link_confirm_desc(
                    $"{Format.Bold(Format.Sanitize(fluxer.Name))} ({FluxerIdMap.WithoutPrefix(fluxer.UserId)})",
                    $"{Format.Bold(Format.Sanitize(discord.Name))} ({discord.UserId})",
                    data.Wallet,
                    data.Bank,
                    data.Xp)));

            if (!await PromptUserConfirmAsync(embed))
            {
                await Response().Error(strs.link_cancelled).SendAsync();
                return;
            }

            var result = await _service.LinkAsync(fluxer.UserId, discord.UserId);
            if (result == LinkResult.Linked)
            {
                await Response().Confirm(strs.link_done).SendAsync();
                return;
            }

            await Response()
                .Error(result switch
                {
                    LinkResult.AlreadyLinked => strs.link_already,
                    LinkResult.UnfinishedGame => strs.link_unfinished_game,
                    _ => strs.link_owns_club
                })
                .SendAsync();
        }

        private async Task<bool> RefuseInternalAsync()
        {
            if (!clients.HasBoth)
            {
                await Response().Error(strs.link_one_platform).SendAsync();
                return true;
            }

            if (!_service.IsLinked(ctx.User.Id))
                return false;

            await Response().Error(strs.link_already).SendAsync();
            return true;
        }
    }
}
