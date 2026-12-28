using NadekoBot.Modules.Permissions.Services;
using NadekoBot.Modules.Utility.LinkFixer;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    [Group]
    public class LinkFixerCommands : NadekoModule<LinkFixerService>
    {
        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageMessages)]
        public async Task LinkFix(string oldDomain, string? newDomain = null)
        {
            if (string.IsNullOrWhiteSpace(newDomain))
            {
                var rmSuccess = await _service.RemoveLinkFixAsync(ctx.Guild.Id, oldDomain);

                if (rmSuccess)
                    await Response().Confirm(strs.linkfix_removed(Format.Bold(oldDomain))).SendAsync();
                else
                    await Response().Error(strs.linkfix_not_found(Format.Bold(oldDomain))).SendAsync();

                return;
            }

            oldDomain = CleanDomain(oldDomain);
            newDomain = newDomain.Trim();

            if (string.IsNullOrWhiteSpace(oldDomain) || string.IsNullOrWhiteSpace(newDomain))
            {
                await Response().Error(strs.linkfix_invalid_domains).SendAsync();
                return;
            }

            var success = await _service.AddLinkFixAsync(ctx.Guild.Id, oldDomain, newDomain);
            if (success)
            {
                await Response().Confirm(strs.linkfix_added(Format.Bold(oldDomain), Format.Bold(newDomain))).SendAsync();
                await WarnIfNoMessageContentAsync("linkfix");
            }
            else
                await Response().Error(strs.linkfix_already_exists(Format.Bold(oldDomain))).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageMessages)]
        public async Task LinkFixEmbed()
        {
            var enabled = await _service.ToggleHideEmbedsAsync(ctx.Guild.Id);
            await Response().Confirm(GetEmbedStatus(enabled)).SendAsync();

            if (!enabled)
                return;

            if (((SocketGuild)ctx.Guild).CurrentUser is { } bot
                && !FilterService.PermissionsIn(bot, (IGuildChannel)ctx.Channel).ManageMessages)
                await Response().Pending(strs.linkfix_bot_cannot_hide_channel).SendAsync();

            await WarnIfNoMessageContentAsync("linkfixembed");
        }

        private static LocStr GetEmbedStatus(bool enabled)
            => enabled ? strs.linkfix_embed_on : strs.linkfix_embed_off;

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task LinkFixList()
        {
            var embedStatus = GetText(GetEmbedStatus(_service.AreEmbedsHidden(ctx.Guild.Id)));
            var linkFixes = _service.GetLinkFixes(ctx.Guild.Id);
            if (linkFixes.Count == 0)
            {
                await Response().Confirm($"{GetText(strs.linkfix_list_none)}\n\n{embedStatus}").SendAsync();
                return;
            }

            var items = linkFixes.Select(x => $"{Format.Bold(x.Key)} -> {Format.Bold(x.Value)}").ToList();

            await Response()
                .Paginated()
                .Items(items)
                .PageSize(10)
                .Page((items, _) =>
                {
                    var eb = CreateEmbed()
                        .WithTitle(GetText(strs.linkfix_list_title))
                        .WithDescription($"{string.Join('\n', items)}\n\n{embedStatus}")
                        .WithOkColor();

                    return eb;
                })
                .SendAsync();
        }

        /// <summary>
        /// Removes protocol and www. from a domain
        /// </summary>
        /// <param name="domain">The domain to clean</param>
        private string CleanDomain(string domain)
        {

            var match = _service.PartialUrlRegex().Match(domain);
            if (!match.Success)
                return string.Empty;

            return match.Groups["domain"].ToString().ToLowerInvariant();

        }
    }
}