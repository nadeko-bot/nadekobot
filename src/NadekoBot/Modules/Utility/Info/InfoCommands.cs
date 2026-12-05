#nullable disable
using NadekoBot.Modules.Patronage;
using System.Text;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    [Group]
    public partial class InfoCommands : NadekoModule
    {
        private readonly DiscordSocketClient _client;
        private readonly IStatsService _stats;
        private readonly IPatronageService _ps;

        public InfoCommands(DiscordSocketClient client, IStatsService stats, IPatronageService ps)
        {
            _client = client;
            _stats = stats;
            _ps = ps;
        }

        [Cmd]
        [OwnerOnly]
        public Task ServerInfo(ulong guildId)
            => InternalServerInfo(guildId);

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public Task ServerInfo()
            => InternalServerInfo(ctx.Guild.Id);

        private async Task InternalServerInfo(ulong guildId)
        {
            var guild = (IGuild)_client.GetGuild(guildId)
                        ?? await _client.Rest.GetGuildAsync(guildId);

            if (guild is null)
                return;

            var ownername = await guild.GetUserAsync(guild.OwnerId);
            var textchn = (await guild.GetTextChannelsAsync()).Count;
            var voicechn = (await guild.GetVoiceChannelsAsync()).Count;
            var channels = $"""
                            {GetText(strs.text_channels(textchn))}
                            {GetText(strs.voice_channels(voicechn))}
                            """;
            var createdAt = new DateTime(2015, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(guild.Id >> 22);
            var features = guild.Features.Value.ToString();
            if (string.IsNullOrWhiteSpace(features))
                features = "-";

            var embed = CreateEmbed()
                .WithAuthor(GetText(strs.server_info))
                .WithTitle(guild.Name)
                .AddField(GetText(strs.id), guild.Id.ToString(), true)
                .AddField(GetText(strs.owner), ownername.ToString(), true)
                .AddField(GetText(strs.members),
                    (guild as SocketGuild)?.MemberCount.ToString() ?? guild.ApproximateMemberCount?.ToString() ?? "?",
                    true)
                .AddField(GetText(strs.channels), channels, true)
                .AddField(GetText(strs.created_at), $"{createdAt:dd.MM.yyyy HH:mm}", true)
                .AddField(GetText(strs.roles), (guild.Roles.Count - 1).ToString(), true)
                .AddField(GetText(strs.features), features)
                .WithOkColor();

            if (Uri.IsWellFormedUriString(guild.IconUrl, UriKind.Absolute))
                embed.WithThumbnailUrl(guild.IconUrl);

            if (guild.Emotes.Any())
            {
                embed.AddField(GetText(strs.custom_emojis) + $"({guild.Emotes.Count})",
                    string.Join(" ", guild.Emotes.Shuffle().Take(20).Select(e => $"{e.Name} {e}")).TrimTo(1020));
            }

            await Response().Embed(embed).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task ChannelInfo(ITextChannel channel = null)
        {
            var ch = channel ?? (ITextChannel)ctx.Channel;
            if (ch is null)
                return;
            var createdAt = new DateTime(2015, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ch.Id >> 22);
            var usercount = (await ch.GetUsersAsync().FlattenAsync()).Count();

            var users = await ch.GetUsersAsync(CacheMode.CacheOnly).FlattenAsync().Pipe(x => x.ToList());


            await Response()
                .Paginated()
                .Items(users)
                .PageSize(20)
                .Page((items, _) =>
                {
                    var embed = CreateEmbed()
                        .WithTitle(ch.Name)
                        .WithDescription(ch.Topic?.SanitizeMentions(true))
                        .AddField(GetText(strs.id), ch.Id.ToString(), true)
                        .AddField(GetText(strs.created_at),
                            TimestampTag.FromDateTime(createdAt, TimestampTagStyles.ShortDateTime),
                            true)
                        .AddField(GetText(strs.users), usercount.ToString(), true)
                        .AddField(GetText(strs.members), string.Join(" · ", items.Select(x => x.DisplayName)))
                        .WithOkColor();

                    return embed;
                })
                .SendAsync();
        }

        [Cmd]
        [RequireUserPermission(GuildPermission.ManageRoles)]
        public async Task RoleInfo([Leftover] SocketRole role)
        {
            if (role.IsEveryone)
                return;

            var createdAt = new DateTime(2015, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc)
                .AddMilliseconds(role.Id >> 22);
            var usercount = role.Members.LongCount();
            var embed = CreateEmbed()
                .WithTitle(role.Name.TrimTo(128))
                .WithDescription(role.Permissions.ToList().Join(" | "))
                .AddField(GetText(strs.id), role.Id.ToString(), true)
                .AddField(GetText(strs.created_at), $"{createdAt:dd.MM.yyyy HH:mm}", true)
                .AddField(GetText(strs.users), usercount.ToString(), true)
                .AddField(GetText(strs.color),
                    $"#{role.Color.R:X2}{role.Color.G:X2}{role.Color.B:X2}",
                    true)
                .AddField(GetText(strs.mentionable), role.IsMentionable.ToString(), true)
                .AddField(GetText(strs.hoisted), role.IsHoisted.ToString(), true)
                .WithOkColor();

            if (!string.IsNullOrWhiteSpace(role.GetIconUrl()))
                embed = embed.WithThumbnailUrl(role.GetIconUrl());

            await Response().Embed(embed).SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        public async Task UserInfo(IGuildUser usr = null)
        {
            var user = usr ?? ctx.User as IGuildUser;

            if (user is null)
                return;

            var embed = CreateEmbed()
                .AddField(GetText(strs.name), Format.Bold(user.ToString()), true);
            if (!string.IsNullOrWhiteSpace(user.Nickname))
                embed.AddField(GetText(strs.nickname), user.Nickname, true);

            var joinedAt = GetJoinedAt(user);

            var everyoneId = user.Guild.EveryoneRole.Id;
            var roleMentions = user.GetRoles()
                .Where(r => r.Id != everyoneId)
                .OrderByDescending(r => r.Position)
                .ThenBy(r => r.Id)
                .Select(r => r.Mention)
                .ToList();

            embed.AddField(GetText(strs.id), user.Id.ToString(), true)
                .AddField(GetText(strs.joined_server), $"{joinedAt?.ToString("dd.MM.yyyy HH:mm") ?? "?"}", true)
                .AddField(GetText(strs.joined_discord), $"{user.CreatedAt:dd.MM.yyyy HH:mm}", true)
                .AddField(GetText(strs.roles),
                    BuildRolesFieldValue(roleMentions, n => GetText(strs.userinfo_roles_more(n))),
                    false)
                .WithOkColor();

            var mPatron = await _ps.GetPatronAsync(user.Id);

            if (mPatron is { } patron && patron.Tier != PatronTier.None)
            {
                embed.WithFooter((int)patron.Tier switch
                {
                    < (int)PatronTier.X => "❤️",
                    < (int)PatronTier.L => "❤️❤️❤️",
                    _ => "❤️❤️❤️❤️❤️",
                });
            }

            var av = user.RealAvatarUrl();
            if (av.IsAbsoluteUri)
                embed.WithThumbnailUrl(av.ToString());

            await Response().Embed(embed).SendAsync();
        }

        private DateTimeOffset? GetJoinedAt(IGuildUser user)
            => user.JoinedAt;

        public static string BuildRolesFieldValue(IReadOnlyList<string> mentions, Func<int, string> moreText)
        {
            if (mentions.Count == 0)
                return "-";

            const int maxLength = EmbedFieldBuilder.MaxFieldValueLength;

            // the count in the suffix only shrinks, so the text for the full count is the longest one
            var reserve = 1 + moreText(mentions.Count).Length;

            var sb = new StringBuilder($"**({mentions.Count})**");
            var added = 0;
            foreach (var mention in mentions)
            {
                var isLast = added == mentions.Count - 1;
                var needed = sb.Length + 1 + mention.Length + (isLast ? 0 : reserve);
                if (needed > maxLength)
                    break;

                sb.Append(' ').Append(mention);
                added++;
            }

            if (added < mentions.Count)
                sb.Append(' ').Append(moreText(mentions.Count - added));

            return sb.ToString();
        }
    }
}