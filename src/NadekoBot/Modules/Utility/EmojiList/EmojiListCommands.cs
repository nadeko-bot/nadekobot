namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    [Group]
    public class EmojiListCommands : NadekoModule
    {
        private const int EMOJIS_PER_PAGE = 20;

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task EmojiList(int page = 1)
        {
            if (--page < 0)
                return;

            var emotes = ctx.Guild.Emotes
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Id)
                .ToList();

            if (emotes.Count == 0)
            {
                await Response().Pending(strs.emojilist_none).SendAsync();
                return;
            }

            var animated = emotes.Count(x => x.Animated);
            var title = GetText(strs.emojilist_title(emotes.Count));
            var counts = GetText(strs.emojilist_counts(emotes.Count - animated, animated));
            var unusable = GetText(strs.emojilist_unusable);
            var botRoleIds = ((SocketGuild)ctx.Guild).CurrentUser?.Roles.Select(x => x.Id).ToHashSet() ?? [];

            await Response()
                .Paginated()
                .Items(emotes)
                .PageSize(EMOJIS_PER_PAGE)
                .CurrentPage(Math.Min(page, (emotes.Count - 1) / EMOJIS_PER_PAGE))
                .Page((items, _) => CreateEmbed()
                    .WithOkColor()
                    .WithTitle(title)
                    .WithDescription(counts
                                     + "\n\n"
                                     + items.Select(x => CanUse(x, botRoleIds)
                                             ? $"{x} `:{x.Name}:`"
                                             : $"`:{x.Name}:` {unusable}")
                                         .Join('\n')))
                .SendAsync();
        }

        private static bool CanUse(GuildEmote emote, HashSet<ulong> botRoleIds)
            => emote.IsAvailable != false
               && (emote.RoleIds.Count == 0 || emote.RoleIds.Any(botRoleIds.Contains));
    }
}
