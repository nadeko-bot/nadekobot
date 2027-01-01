using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NadekoBot.Common.Fluxer;

/// <summary>
/// The bot and Discord.Net make links, pictures and emojis for Discord. This class makes the same things for Fluxer.
/// A program uses one Fluxer server, so its addresses are set one time, before the first message.
/// </summary>
public static partial class FluxerLinks
{
    private const string DEFAULT_AVATAR_FOLDER = "avatars";
    private const int DEFAULT_AVATARS = 6;

    private static volatile Server? _server;

    // The custom emojis which come with the bot are only on Discord.
    private static readonly FrozenDictionary<string, string> _emojis = new Dictionary<string, string>
    {
        ["ocean"] = "🌊",
        ["river"] = "🏞️",
        ["lake"] = "💧",
        ["swamp"] = "🌿",
        ["reef"] = "🪸",
        ["bass"] = "🐟",
        ["plasticbag"] = "🛍️",
        ["hart"] = "❤️"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static void Use(FluxerInstance instance, AccountLinks links)
        => _server = new(instance, links, new(
            $@"(?:{Regex.Escape(WithoutScheme(instance.Invite))}/|{Regex.Escape(WithoutScheme(instance.WebApp))}/(?:#/)?invite/)[a-z0-9-]{{2,32}}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            new(new Uri(instance.WebApp).Authority, links));

    /// <summary>The id which the member has on the platform of the server, as the platform writes it.</summary>
    public static ulong GetShownId(IUser user)
        => _server?.Links.GetShownId(user) ?? user.Id;

    /// <summary>The text of a file from a member. The translator does not see what is in a file.</summary>
    public static string ReadFile(string text, ulong placeId)
        => FluxerIdMap.IsFluxer(placeId) && _server is { } server ? server.Ids.TextToBot(text) : text;

    /// <summary>The text for a file to a member, with the ids and the links of the platform.</summary>
    public static string WriteFile(string text, ulong placeId)
        => FluxerIdMap.IsFluxer(placeId) && _server is { } server ? server.Ids.TextToFluxer(text) : text;

    public static string GetInviteUrl(ulong guildId, string code)
        => FluxerIdMap.IsFluxer(guildId) && _server is { } server
            ? $"{server.Instance.Invite}/{code}"
            : $"https://discord.gg/{code}";

    /// <summary>On Discord only the invites of Discord count. On Fluxer the invites of both platforms count.</summary>
    /// <param name="placeId">The id of the channel or the server of the text.</param>
    public static bool HasInvite(string text, ulong placeId)
        => text.IsDiscordInvite()
           || (FluxerIdMap.IsFluxer(placeId)
               && (PublicInviteRegex().IsMatch(text) || _server?.OwnInvite.IsMatch(text) == true));

    /// <summary>The avatar of a member who has it on Fluxer, or null when the picture is on Discord.</summary>
    public static string? GetAvatarUrl(ulong userId, string? hash)
    {
        if (_server is not { } server)
            return null;

        var hasHash = !string.IsNullOrWhiteSpace(hash);
        if (hasHash ? !IsFluxerHash(hash) : !FluxerIdMap.IsFluxer(userId))
            return null;

        var id = FluxerIdMap.WithoutPrefix(server.Links.ToFluxer(userId));
        return hasHash
            ? $"{server.Instance.Media}/avatars/{id}/{hash}.png?size=128&animated=false"
            : $"{server.Instance.StaticCdn}/{DEFAULT_AVATAR_FOLDER}/{id % DEFAULT_AVATARS}.png";
    }

    /// <summary>The address of a custom emoji or a sticker, on the platform which has it.</summary>
    public static string GetFileUrl(string discordUrl)
        => _server is { } server
            ? DiscordUrlRegex().Replace(discordUrl,
                m => ReadId(m.Groups["id"]) is { } id && FluxerIdMap.IsFluxer(id)
                    ? UrlToFluxer(m, server.Instance)
                        .Replace(m.Groups["id"].Value, FluxerIdMap.WithoutPrefix(id).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    : m.Value)
            : discordUrl;

    /// <summary>Changes the text of the bot. The ids in it still have the prefix.</summary>
    public static string ToFluxer(string text)
    {
        if (_server is { } server && text.Contains("https://", StringComparison.Ordinal))
            text = DiscordUrlRegex().Replace(text, m => UrlToFluxer(m, server.Instance));

        return text.Contains(':', StringComparison.Ordinal) && text.Contains('<', StringComparison.Ordinal)
            ? EmojiRegex().Replace(text, static m =>
            {
                if (ReadId(m.Groups["id"]) is not { } id || FluxerIdMap.IsFluxer(id))
                    return m.Value;

                var name = m.Groups["name"].Value;
                return _emojis.GetValueOrDefault(name) ?? $":{name}:";
            })
            : text;
    }

    private static string UrlToFluxer(Match m, FluxerInstance instance)
    {
        if (m.Groups["default"] is { Success: true } number)
            return $"{instance.StaticCdn}/{DEFAULT_AVATAR_FOLDER}/{number.Value}.png";

        var hash = m.Groups["hash"].Value;
        if (ReadId(m.Groups["id"]) is not { } id || (!FluxerIdMap.IsFluxer(id) && !IsFluxerHash(hash)))
            return m.Value;

        if (m.Groups["web"] is { Success: true } web)
            return $"{instance.WebApp}/{web.Value}";

        var url = $"{instance.Media}/{m.Groups["media"].Value}{m.Groups["query"].Value}";
        var separator = m.Groups["query"].Success ? '&' : '?';

        // Fluxer puts all the frames of an animated picture into one PNG, and an emoji does not move without a request.
        return m.Groups["ext"].Value switch
        {
            "png" when hash.StartsWith("a_", StringComparison.Ordinal) => $"{url}{separator}animated=false",
            "gif" when hash.Length == 0 => $"{url}{separator}animated=true",
            _ => url
        };
    }

    // A linked member has the Discord id on Fluxer, so only the hash tells where the picture is. On Discord it has 32 characters.
    private static bool IsFluxerHash(string? hash)
        => hash is not null && FluxerHashRegex().IsMatch(hash);

    private static ulong? ReadId(Group group)
        => ulong.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static string WithoutScheme(string url)
        => url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];

    [GeneratedRegex("^(?:a_)?[0-9a-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex FluxerHashRegex();

    [GeneratedRegex(@"<a?:(?<name>\w{2,32}):(?<id>[0-9]{17,19})>", RegexOptions.CultureInvariant)]
    private static partial Regex EmojiRegex();

    [GeneratedRegex(
        @"(?:fluxer\.gg/(?:#/)?(?:invite/)?|(?:(?:web\.)?(?:canary\.)?fluxer\.app|(?:canary\.)?fluxer\.com)/(?:#/)?invite/|fluxer:/*(?:-/)?invite/)[a-z0-9-]{2,32}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicInviteRegex();

    [GeneratedRegex(
        """
        https://(?:
          cdn\.discordapp\.com/embed/avatars/(?<default>[0-5])\.png
          |cdn\.discordapp\.com/(?<media>
              (?:(?:avatars|banners|icons|splashes|role-icons|emojis|stickers)/(?<id>[0-9]{17,19})
                |guilds/(?<id>[0-9]{17,19})/users/[0-9]{17,19}/(?:avatars|banners))
              (?:/(?<hash>(?:a_)?[0-9a-f]+))?
              \.(?<ext>png|jpg|jpeg|gif|webp))
            (?<query>\?[a-z0-9=&]+)?
          |discord(?:app)?\.com/(?<web>
              channels/(?:@me|[0-9]{17,19})/(?<id>[0-9]{17,19})
              |oauth2/authorize\?client_id=(?<id>[0-9]{17,19}))
        )
        """,
        RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex DiscordUrlRegex();

    private sealed record Server(FluxerInstance Instance, AccountLinks Links, Regex OwnInvite, FluxerIdMap Ids);
}
