using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Db.Models;

namespace NadekoBot.Hosted;

public readonly record struct StoredUser(string? Username, string? AvatarUrl);

// Names and avatars come from the cache or from what the bot stored last; the bot never calls Discord only for them.
public static class StoredUsers
{
    public const ushort AVATAR_SIZE = 64;

    // ndkloud drops any other avatar link, because an image from another host would see the IP of each viewer.
    public const string CDN_PREFIX = "https://cdn.discordapp.com/";

    private const int MAX_IMAGE_HASH_LENGTH = 64;

    // Members who left or are not cached on large servers still have the row the bot stored last.
    public static async Task<Dictionary<ulong, StoredUser>> ReadAsync(DbService db, List<ulong> userIds)
    {
        if (userIds.Count == 0)
            return [];

        await using var ctx = db.GetDbContext();
        var rows = await ctx.GetTable<DiscordUser>()
                            .Where(x => userIds.Contains(x.UserId))
                            .Select(x => new { x.UserId, x.Username, x.AvatarId })
                            .ToArrayAsyncLinqToDB();

        var result = new Dictionary<ulong, StoredUser>(rows.Length);
        foreach (var row in rows)
            result[row.UserId] = new(KnownName(row.Username), StoredAvatarUrl(row.UserId, row.AvatarId));

        return result;
    }

    // Currency and xp code insert rows with the "??Unknown" placeholder; .cacheusers fills in the real name later.
    private static string? KnownName(string? name)
        => string.IsNullOrWhiteSpace(name) || name.StartsWith("??", StringComparison.Ordinal) ? null : name;

    // The server avatar first, then the user avatar; Discord's default avatar when the user has neither.
    public static string? MemberAvatarUrl(SocketGuildUser member)
        => OnCdn(member.GetGuildAvatarUrl(ImageFormat.Auto, AVATAR_SIZE)
                 ?? member.GetDisplayAvatarUrl(ImageFormat.Auto, AVATAR_SIZE));

    public static string? UserAvatarUrl(SocketUser user)
        => OnCdn(user.GetDisplayAvatarUrl(ImageFormat.Auto, AVATAR_SIZE));

    // The owner can change the table with SQL, so a stored id must look like a Discord image hash.
    public static string? StoredAvatarUrl(ulong userId, string? avatarId)
        => IsImageHash(avatarId)
            ? OnCdn(CDN.GetUserAvatarUrl(userId, avatarId, AVATAR_SIZE, ImageFormat.Auto))
            : null;

    private static bool IsImageHash([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MAX_IMAGE_HASH_LENGTH)
            return false;

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }

        return true;
    }

    private static string? OnCdn(string? url)
        => url is not null && url.StartsWith(CDN_PREFIX, StringComparison.Ordinal) ? url : null;
}
