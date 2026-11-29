using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Xp;
using OneOf.Types;
using OneOf;

namespace NadekoBot.Modules.Administration.Services;

public sealed class ReactionRolesService : IReadyExecutor, INService, IReactionRoleService
{
    private readonly DbService _db;
    private readonly DiscordSocketClient _client;
    private readonly IBotCreds _creds;
    private readonly XpFormulaService _xpFormula;

    private ConcurrentDictionary<ulong, List<ReactionRoleV2>> _cache;
    private readonly Lock _cacheLock = new();
    private readonly SemaphoreSlim _assignementLock = new(1, 1);

    public ReactionRolesService(
        DiscordSocketClient client,
        DbService db,
        IBotCreds creds,
        XpFormulaService xpFormula)
    {
        _db = db;
        _client = client;
        _creds = creds;
        _xpFormula = xpFormula;
        _cache = new();
    }

    public async Task OnReadyAsync()
    {
        await using var uow = _db.GetDbContext();
        var reros = await uow.GetTable<ReactionRoleV2>()
                             .Where(Queries.GuildOnShard<ReactionRoleV2>(x => x.GuildId, _creds.TotalShards, _client.ShardId))
                             .ToListAsyncLinqToDB();

        foreach (var group in reros.GroupBy(x => x.MessageId))
        {
            _cache[group.Key] = group.ToList();
        }

        _client.ReactionAdded += ClientOnReactionAdded;
        _client.ReactionRemoved += ClientOnReactionRemoved;
    }

    private async Task<(IGuildUser, IRole)> GetUserAndRoleAsync(
        ulong userId,
        ReactionRoleV2 rero)
    {
        var guild = _client.GetGuild(rero.GuildId);
        var role = guild?.GetRole(rero.RoleId);

        if (guild is null || role is null)
            return default;

        var user = guild.GetUser(userId) as IGuildUser
                   ?? await _client.Rest.GetGuildUserAsync(guild.Id, userId);

        if (user is null)
            return default;

        return (user, role);
    }

    private Task ClientOnReactionRemoved(
        Cacheable<IUserMessage, ulong> cmsg,
        Cacheable<IMessageChannel, ulong> ch,
        SocketReaction r)
    {
        if (!_cache.TryGetValue(cmsg.Id, out var reros))
            return Task.CompletedTask;

        _ = Task.Run(async () =>
        {
            var emote = await GetFixedEmoteAsync(cmsg, r.Emote);

            var rero = reros.FirstOrDefault(x => x.Emote == emote.Name
                                                 || x.Emote == emote.ToString());
            if (rero is null)
                return;

            var (user, role) = await GetUserAndRoleAsync(r.UserId, rero);

            if (user.IsBot)
                return;

            await _assignementLock.WaitAsync();
            try
            {
                if (user.RoleIds.Contains(role.Id))
                {
                    await user.RemoveRoleAsync(role.Id,
                        new RequestOptions()
                        {
                            AuditLogReason = $"Reaction role"
                        });
                }
            }
            finally
            {
                _assignementLock.Release();
            }
        });

        return Task.CompletedTask;
    }


    // had to add this because for some reason, reactionremoved event's reaction doesn't have IsAnimated set,
    // causing the .ToString() to be wrong on animated custom emotes
    private async Task<IEmote> GetFixedEmoteAsync(
        Cacheable<IUserMessage, ulong> cmsg,
        IEmote inputEmote)
    {
        // this should only run for emote
        if (inputEmote is not Emote e)
            return inputEmote;

        // try to get the message and pull
        var msg = await cmsg.GetOrDownloadAsync();

        var emote = msg.Reactions.Keys.FirstOrDefault(x => e.Equals(x));
        return emote ?? inputEmote;
    }

    private Task ClientOnReactionAdded(
        Cacheable<IUserMessage, ulong> msg,
        Cacheable<IMessageChannel, ulong> ch,
        SocketReaction r)
    {
        if (!_cache.TryGetValue(msg.Id, out var reros))
            return Task.CompletedTask;

        _ = Task.Run(async () =>
        {
            var rero = reros.FirstOrDefault(x => x.Emote == r.Emote.Name || x.Emote == r.Emote.ToString());
            if (rero is null)
                return;

            var (user, role) = await GetUserAndRoleAsync(r.UserId, rero);

            if (user.IsBot)
                return;

            await _assignementLock.WaitAsync();
            try
            {
                if (!user.RoleIds.Contains(role.Id))
                {
                    // first check if there is a level requirement
                    // and if there is, make sure user satisfies it
                    if (rero.LevelReq > 0)
                    {
                        await using var ctx = _db.GetDbContext();
                        var f = _xpFormula.GetFormula(user.GuildId);
                        var levelData = await ctx.GetTable<UserXpStats>()
                                                 .GetLevelDataFor(user.GuildId, user.Id, f.A, f.C);

                        if (levelData.Level < rero.LevelReq)
                            return;
                    }

                    // group 0 is not exclusive
                    if (rero.Group != 0
                        && !await RemoveSameGroupPicksAsync(msg, ch.Id, user, rero.Group, role.Id, reros))
                        return;

                    await user.AddRoleAsync(role.Id,
                        new()
                        {
                            AuditLogReason = "Reaction role"
                        });
                }
            }
            finally
            {
                _assignementLock.Release();
            }
        });

        return Task.CompletedTask;
    }

    // false when the member can still hold another role of the group, so the new role must not be added
    private async Task<bool> RemoveSameGroupPicksAsync(
        Cacheable<IUserMessage, ulong> msg,
        ulong channelId,
        IGuildUser user,
        int group,
        ulong newRoleId,
        List<ReactionRoleV2> reros)
    {
        IGuildUser? member;
        try
        {
            // the cached roles can miss a role which the previous click gave a moment ago
            member = await _client.Rest.GetGuildUserAsync(user.GuildId, user.Id);
        }
        catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
        {
            Log.Warning(ex,
                "Unable to get member {UserId} in {GuildId} for an exclusive reaction role",
                user.Id,
                user.GuildId);
            return false;
        }

        if (member is null)
            return false;

        var held = reros
                   .Where(x => x.Group == group
                               && x.RoleId != newRoleId
                               && member.RoleIds.Contains(x.RoleId))
                   .ToArray();

        if (held.Length == 0)
            return true;

        try
        {
            await member.RemoveRolesAsync(held.Select(x => x.RoleId).Distinct(),
                new RequestOptions()
                {
                    AuditLogReason = "Reaction role exclusive group"
                });
        }
        catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
        {
            Log.Warning(ex,
                "Unable to remove exclusive reaction roles from {UserId} in {GuildId}",
                user.Id,
                user.GuildId);
            return false;
        }

        // a 403 counts toward the ip block, so check the permissions of the message fetch and the reaction removal
        if (_client.GetGuild(user.GuildId) is not { } guild
            || guild.GetChannel(channelId) is not { } channel
            || guild.CurrentUser.GetPermissions(channel) is not { ManageMessages: true, ReadMessageHistory: true })
            return true;

        try
        {
            var m = await msg.GetOrDownloadAsync();
            if (m is null)
                return true;

            foreach (var other in held)
                await m.RemoveReactionAsync(other.Emote.ToIEmote(), member);
        }
        catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
        {
            Log.Warning(ex,
                "Unable to remove exclusive reaction from {UserId} in {GuildId}",
                user.Id,
                user.GuildId);
        }

        return true;
    }

    /// <summary>
    /// Adds a single reaction role
    /// </summary>
    /// <param name="guild">Guild where to add a reaction role</param>
    /// <param name="msg">Message to which to add a reaction role</param>
    /// <param name="emote"></param>
    /// <param name="role"></param>
    /// <param name="group"></param>
    /// <param name="levelReq"></param>
    /// <returns>The result of the operation</returns>
    public async Task<OneOf<Success, Error>> AddReactionRole(
        IGuild guild,
        IMessage msg,
        string emote,
        IRole role,
        int group = 0,
        int levelReq = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(group);
        ArgumentOutOfRangeException.ThrowIfNegative(levelReq);

        await using var ctx = _db.GetDbContext();

        await ctx.GetTable<ReactionRoleV2>()
                 .InsertOrUpdateAsync(() => new()
                     {
                         GuildId = guild.Id,
                         ChannelId = msg.Channel.Id,

                         MessageId = msg.Id,
                         Emote = emote,

                         RoleId = role.Id,
                         Group = group,
                         LevelReq = levelReq
                     },
                     (old) => new()
                     {
                         RoleId = role.Id,
                         Group = group,
                         LevelReq = levelReq
                     },
                     () => new()
                     {
                         MessageId = msg.Id,
                         Emote = emote,
                     });

        var obj = new ReactionRoleV2()
        {
            GuildId = guild.Id,
            MessageId = msg.Id,
            Emote = emote,
            RoleId = role.Id,
            Group = group,
            LevelReq = levelReq
        };

        lock (_cacheLock)
        {
            _cache.AddOrUpdate(msg.Id,
                _ => [obj],
                (_, list) =>
                {
                    list.RemoveAll(x => x.Emote == emote);
                    list.Add(obj);
                    return list;
                });
        }

        return new Success();
    }

    /// <summary>
    /// Get all reaction roles on the specified server
    /// </summary>
    /// <param name="guildId"></param>
    /// <returns></returns>
    public async Task<IReadOnlyCollection<ReactionRoleV2>> GetReactionRolesAsync(ulong guildId)
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<ReactionRoleV2>()
                        .Where(x => x.GuildId == guildId)
                        .ToListAsync();
    }

    /// <summary>
    /// Remove reaction roles on the specified message
    /// </summary>
    /// <param name="guildId"></param>
    /// <param name="messageId"></param>
    /// <returns></returns>
    public async Task<bool> RemoveReactionRoles(ulong guildId, ulong messageId)
    {
        // guildid is used for quick index lookup
        await using var ctx = _db.GetDbContext();
        var changed = await ctx.GetTable<ReactionRoleV2>()
                               .Where(x => x.GuildId == guildId && x.MessageId == messageId)
                               .DeleteAsync();

        _cache.TryRemove(messageId, out _);

        if (changed == 0)
            return false;

        return true;
    }

    /// <summary>
    /// Remove all reaction roles in the specified server
    /// </summary>
    /// <param name="guildId"></param>
    /// <returns></returns>
    public async Task<int> RemoveAllReactionRoles(ulong guildId)
    {
        await using var ctx = _db.GetDbContext();
        var output = await ctx.GetTable<ReactionRoleV2>()
                              .Where(x => x.GuildId == guildId)
                              .DeleteWithOutputAsync(x => x.MessageId);

        lock (_cacheLock)
        {
            foreach (var o in output)
            {
                _cache.TryRemove(o, out _);
            }
        }

        return output.Length;
    }

    public async Task<IReadOnlyCollection<IEmote>> TransferReactionRolesAsync(
        ulong guildId,
        ulong fromMessageId,
        ulong toMessageId)
    {
        await using var ctx = _db.GetDbContext();
        var updated = ctx.GetTable<ReactionRoleV2>()
                         .Where(x => x.GuildId == guildId && x.MessageId == fromMessageId)
                         .UpdateWithOutput(old => new()
                             {
                                 MessageId = toMessageId
                             },
                             (old, neu) => neu);
        lock (_cacheLock)
        {
            if (_cache.TryRemove(fromMessageId, out var data))
            {
                if (_cache.TryGetValue(toMessageId, out var newData))
                {
                    newData.AddRange(data);
                }
                else
                {
                    _cache[toMessageId] = data;
                }
            }
        }

        return updated.Select(x => x.Emote.ToIEmote()).ToList();
    }

    public async Task<IReadOnlyCollection<ReactionRoleV2>> GetReactionRolesForRoleAsync(
        ulong guildId,
        ulong messageId,
        ulong roleId)
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<ReactionRoleV2>()
                        .Where(x => x.GuildId == guildId
                                    && x.MessageId == messageId
                                    && x.RoleId == roleId)
                        .ToListAsyncLinqToDB();
    }

    public async Task<string?> RemoveReactionRoleAsync(ulong guildId, ulong messageId, string emote)
    {
        await using var ctx = _db.GetDbContext();
        var deleted = await ctx.GetTable<ReactionRoleV2>()
                               .Where(x => x.GuildId == guildId
                                            && x.MessageId == messageId
                                            && x.Emote == emote)
                               .DeleteWithOutputAsync(x => x.Emote);

        if (deleted.Length == 0)
            return null;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(messageId, out var list))
            {
                list.RemoveAll(x => x.Emote == emote);
                if (list.Count == 0)
                    _cache.TryRemove(messageId, out _);
            }
        }

        return deleted[0];
    }

    public async Task<string?> ChangeReactionRoleEmoteAsync(
        ulong guildId,
        ulong messageId,
        string oldEmote,
        string newEmote)
    {
        await using var ctx = _db.GetDbContext();
        var updated = await ctx.GetTable<ReactionRoleV2>()
                               .Where(x => x.GuildId == guildId
                                            && x.MessageId == messageId
                                            && x.Emote == oldEmote)
                               .Set(x => x.Emote, newEmote)
                               .UpdateAsync();

        if (updated == 0)
            return null;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(messageId, out var list))
            {
                var entry = list.FirstOrDefault(x => x.Emote == oldEmote);
                if (entry is not null)
                    entry.Emote = newEmote;
            }
        }

        return oldEmote;
    }
}