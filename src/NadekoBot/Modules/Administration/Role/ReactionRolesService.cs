using System.Net;
using System.Threading.Channels;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Xp;
using OneOf.Types;
using OneOf;

namespace NadekoBot.Modules.Administration.Services;

public sealed class ReactionRolesService : IReadyExecutor, INService, IReactionRoleService
{
    // one member's events always go to one worker, so they run in order and a slow member blocks only that worker
    private const int WORKERS = 4;

    // 1,000 events for each shard in total, the same as the auto-assign role queue
    private const int QUEUE_CAPACITY = 250;

    private static readonly QueueDropWarning _queueDropWarning = new("reaction role");

    // a 403 counts toward the ip block, so the bot does not try a refused role again for a while
    private static readonly TimeSpan _roleBlockTime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan _loadWait = TimeSpan.FromSeconds(30);

    private readonly DbService _db;
    private readonly DiscordSocketClient _client;
    private readonly IBotCreds _creds;
    private readonly XpFormulaService _xpFormula;
    private readonly TimeProvider _time;

    // the workers read the arrays without a lock, so a writer replaces an array under _cacheLock and never changes one
    private readonly ConcurrentDictionary<ulong, ReactionRoleV2[]> _cache = new();
    private readonly Lock _cacheLock = new();
    private readonly Channel<ReactionEvent>[] _queues = new Channel<ReactionEvent>[WORKERS];

    // the startup load replaces the cache entries with the rows that it read, so a writer waits for it to end
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly ConcurrentDictionary<(ulong GuildId, ulong RoleId), DateTimeOffset> _blockedRoles = new();
    private readonly Lock _blockLock = new();

    public ReactionRolesService(
        DiscordSocketClient client,
        DbService db,
        IBotCreds creds,
        XpFormulaService xpFormula,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _client = client;
        _creds = creds;
        _xpFormula = xpFormula;
        _time = timeProvider ?? TimeProvider.System;

        for (var i = 0; i < _queues.Length; i++)
        {
            // a member's newest event is the latest choice, so a full queue drops the oldest event
            _queues[i] = Channel.CreateBounded<ReactionEvent>(
                new BoundedChannelOptions(QUEUE_CAPACITY)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                },
                static _ => _queueDropWarning.Dropped());
        }
    }

    public async Task OnReadyAsync()
    {
        try
        {
            await using var uow = _db.GetDbContext();
            var reros = await uow.GetTable<ReactionRoleV2>()
                                 .Where(Queries.GuildOnShard<ReactionRoleV2>(x => x.GuildId, _creds.TotalShards, _client.ShardId))
                                 .ToListAsyncLinqToDB();

            lock (_cacheLock)
            {
                foreach (var group in reros.GroupBy(x => x.MessageId))
                {
                    _cache[group.Key] = group.ToArray();
                }
            }
        }
        finally
        {
            _loaded.TrySetResult();
        }

        foreach (var queue in _queues)
        {
            var reader = queue.Reader;
            _ = Task.Run(() => WorkerLoopAsync(reader));
        }

        _client.ReactionAdded += ClientOnReactionAdded;
        _client.ReactionRemoved += ClientOnReactionRemoved;
    }

    // call after the database write and before the cache change, so the change applies on top of the loaded rows
    private async Task WaitForLoadAsync()
    {
        try
        {
            await _loaded.Task.WaitAsync(_loadWait);
        }
        catch (TimeoutException)
        {
            Log.Warning("Reaction roles did not load in {Seconds} seconds, so the cache can miss a change",
                _loadWait.TotalSeconds);
        }
    }

    private Task ClientOnReactionAdded(
        Cacheable<IUserMessage, ulong> msg,
        Cacheable<IMessageChannel, ulong> ch,
        SocketReaction r)
    {
        QueueReaction(true, msg, ch.Id, r);
        return Task.CompletedTask;
    }

    private Task ClientOnReactionRemoved(
        Cacheable<IUserMessage, ulong> msg,
        Cacheable<IMessageChannel, ulong> ch,
        SocketReaction r)
    {
        QueueReaction(false, msg, ch.Id, r);
        return Task.CompletedTask;
    }

    private void QueueReaction(
        bool added,
        Cacheable<IUserMessage, ulong> msg,
        ulong channelId,
        SocketReaction r)
    {
        if (!_cache.ContainsKey(msg.Id))
            return;

        if (r.UserId == _client.CurrentUser?.Id)
            return;

        if (r.User is { IsSpecified: true, Value.IsBot: true })
            return;

        var worker = (int)(r.UserId % WORKERS);
        _queues[worker].Writer.TryWrite(new(added, msg, channelId, r.UserId, r.Emote));
    }

    private async Task WorkerLoopAsync(ChannelReader<ReactionEvent> reader)
    {
        await foreach (var ev in reader.ReadAllAsync())
        {
            try
            {
                if (ev.Added)
                    await HandleAddedAsync(ev);
                else
                    await HandleRemovedAsync(ev);
            }
            catch (Exception ex)
            {
                Log.Warning(ex,
                    "Error in the reaction role of {UserId} on message {MessageId}",
                    ev.UserId,
                    ev.Message.Id);
            }
        }
    }

    private async Task<(IGuildUser? User, IRole? Role)> GetUserAndRoleAsync(
        ulong userId,
        ReactionRoleV2 rero)
    {
        var guild = _client.GetGuild(rero.GuildId);
        var role = guild?.GetRole(rero.RoleId);

        if (guild is null || role is null)
            return default;

        if (!CanAssign(guild, role))
            return default;

        IGuildUser? user = guild.GetUser(userId);
        if (user is null)
        {
            try
            {
                user = await _client.Rest.GetGuildUserAsync(guild.Id, userId);
            }
            catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
            {
                Log.Warning(ex,
                    "Unable to get member {UserId} in {GuildId} for a reaction role",
                    userId,
                    guild.Id);
                return default;
            }
        }

        if (user is null)
            return default;

        return (user, role);
    }

    // a 403 counts toward the ip block, so the bot calls only for a role which the cache shows it can assign
    private bool CanAssign(SocketGuild guild, SocketRole role)
        => guild.CurrentUser is not null
           && RoleChecks.CanBotAssign(guild, role)
           && !IsRoleBlocked(guild.Id, role.Id);

    private bool IsRoleBlocked(ulong guildId, ulong roleId)
        => _blockedRoles.TryGetValue((guildId, roleId), out var until)
           && until > _time.GetUtcNow();

    private void BlockRole(ulong guildId, ulong roleId, HttpException ex)
    {
        var now = _time.GetUtcNow();
        lock (_blockLock)
        {
            foreach (var (key, until) in _blockedRoles)
            {
                if (until <= now)
                    _blockedRoles.TryRemove(key, out _);
            }

            if (!_blockedRoles.TryAdd((guildId, roleId), now + _roleBlockTime))
                return;
        }

        Log.Warning(ex,
            "Discord refused reaction role {RoleId} in {GuildId}, the bot skips the role for {Minutes} minutes",
            roleId,
            guildId,
            _roleBlockTime.TotalMinutes);
    }

    // the remove event has no animated flag, so the text of a custom emote can differ, but its id cannot
    private static ReactionRoleV2? FindReactionRole(ReactionRoleV2[] reros, IEmote emote)
    {
        if (emote is Emote custom)
        {
            foreach (var rero in reros)
            {
                if (rero.Emote is not null && Emote.TryParse(rero.Emote, out var stored) && stored.Id == custom.Id)
                    return rero;
            }

            return null;
        }

        foreach (var rero in reros)
        {
            if (rero.Emote == emote.Name || rero.Emote == emote.ToString())
                return rero;
        }

        return null;
    }

    private async Task HandleRemovedAsync(ReactionEvent ev)
    {
        // the reaction role can be gone while the event waits in the queue
        if (!_cache.TryGetValue(ev.Message.Id, out var reros))
            return;

        var rero = FindReactionRole(reros, ev.Emote);
        if (rero is null)
            return;

        var (user, role) = await GetUserAndRoleAsync(ev.UserId, rero);
        if (user is null || role is null || user.IsBot)
            return;

        // no check of the cached roles: without the server members intent, they never show a role which the bot added
        try
        {
            await user.RemoveRoleAsync(role.Id,
                new RequestOptions()
                {
                    AuditLogReason = $"Reaction role"
                });
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            BlockRole(user.GuildId, role.Id, ex);
        }
        catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
        {
            Log.Warning(ex,
                "Unable to remove reaction role {RoleId} from {UserId} in {GuildId}",
                role.Id,
                user.Id,
                user.GuildId);
        }
    }

    private async Task HandleAddedAsync(ReactionEvent ev)
    {
        // the reaction role can be gone while the event waits in the queue
        if (!_cache.TryGetValue(ev.Message.Id, out var reros))
            return;

        var rero = FindReactionRole(reros, ev.Emote);
        if (rero is null)
            return;

        var (user, role) = await GetUserAndRoleAsync(ev.UserId, rero);
        if (user is null || role is null || user.IsBot)
            return;

        if (user.RoleIds.Contains(role.Id))
            return;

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
            && !await RemoveSameGroupPicksAsync(ev.Message, ev.ChannelId, user, rero.Group, role.Id, reros))
            return;

        try
        {
            await user.AddRoleAsync(role.Id,
                new()
                {
                    AuditLogReason = "Reaction role"
                });
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            BlockRole(user.GuildId, role.Id, ex);
        }
        catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
        {
            Log.Warning(ex,
                "Unable to add reaction role {RoleId} to {UserId} in {GuildId}",
                role.Id,
                user.Id,
                user.GuildId);
        }
    }

    // false when the member can still hold another role of the group, so the new role must not be added
    private async Task<bool> RemoveSameGroupPicksAsync(
        Cacheable<IUserMessage, ulong> msg,
        ulong channelId,
        IGuildUser user,
        int group,
        ulong newRoleId,
        ReactionRoleV2[] reros)
    {
        if (_client.GetGuild(user.GuildId) is not { } guild)
            return false;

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

        var heldRoleIds = held.Select(x => x.RoleId).Distinct().ToArray();
        foreach (var roleId in heldRoleIds)
        {
            if (guild.GetRole(roleId) is not { } heldRole || !CanAssign(guild, heldRole))
                return false;
        }

        // one call for each role, as RemoveRolesAsync makes, so a 403 names its role
        foreach (var roleId in heldRoleIds)
        {
            try
            {
                await member.RemoveRoleAsync(roleId,
                    new RequestOptions()
                    {
                        AuditLogReason = "Reaction role exclusive group"
                    });
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                BlockRole(guild.Id, roleId, ex);
                return false;
            }
            catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
            {
                Log.Warning(ex,
                    "Unable to remove exclusive reaction roles from {UserId} in {GuildId}",
                    user.Id,
                    user.GuildId);
                return false;
            }
        }

        // a 403 counts toward the ip block, so check the permissions of the message fetch and the reaction removal
        if (guild.GetChannel(channelId) is not { } channel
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

        await using (var ctx = _db.GetDbContext())
        {
            await using var lctx = ctx.CreateLinqToDBConnection();

            // linq2db InsertOrUpdate is an update, then an insert, so two parallel calls fail on the unique index
            await lctx.ExecuteAsync(
                """
                INSERT INTO ReactionRoles (GuildId, ChannelId, MessageId, Emote, RoleId, "Group", LevelReq)
                VALUES (@guildId, @channelId, @messageId, @emote, @roleId, @group, @levelReq)
                ON CONFLICT (MessageId, Emote) DO UPDATE
                SET ChannelId = excluded.ChannelId,
                    RoleId = excluded.RoleId,
                    "Group" = excluded."Group",
                    LevelReq = excluded.LevelReq;
                """,
                new DataParameter("@guildId", (long)guild.Id, DataType.Int64),
                new DataParameter("@channelId", (long)msg.Channel.Id, DataType.Int64),
                new DataParameter("@messageId", (long)msg.Id, DataType.Int64),
                new DataParameter("@emote", emote, DataType.NVarChar),
                new DataParameter("@roleId", (long)role.Id, DataType.Int64),
                new DataParameter("@group", group, DataType.Int32),
                new DataParameter("@levelReq", levelReq, DataType.Int32));
        }

        var obj = new ReactionRoleV2()
        {
            GuildId = guild.Id,
            ChannelId = msg.Channel.Id,
            MessageId = msg.Id,
            Emote = emote,
            RoleId = role.Id,
            Group = group,
            LevelReq = levelReq
        };

        await WaitForLoadAsync();
        lock (_cacheLock)
        {
            _cache[msg.Id] = _cache.TryGetValue(msg.Id, out var list)
                ? [..list.Where(x => x.Emote != emote), obj]
                : [obj];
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
        int changed;

        // guildid is used for quick index lookup
        await using (var ctx = _db.GetDbContext())
        {
            changed = await ctx.GetTable<ReactionRoleV2>()
                               .Where(x => x.GuildId == guildId && x.MessageId == messageId)
                               .DeleteAsync();
        }

        // the delete is filtered by guild, the cache is not, so an id from another guild must not clear its entry
        if (changed == 0)
            return false;

        await WaitForLoadAsync();
        lock (_cacheLock)
        {
            _cache.TryRemove(messageId, out _);
        }

        return true;
    }

    /// <summary>
    /// Remove all reaction roles in the specified server
    /// </summary>
    /// <param name="guildId"></param>
    /// <returns></returns>
    public async Task<int> RemoveAllReactionRoles(ulong guildId)
    {
        ulong[] output;
        await using (var ctx = _db.GetDbContext())
        {
            output = await ctx.GetTable<ReactionRoleV2>()
                              .Where(x => x.GuildId == guildId)
                              .DeleteWithOutputAsync(x => x.MessageId);
        }

        await WaitForLoadAsync();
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
        ulong toChannelId,
        ulong toMessageId)
    {
        ReactionRoleV2[] moved;
        await using (var ctx = _db.GetDbContext())
        {
            var table = ctx.GetTable<ReactionRoleV2>();

            // an emote which the target message already has stays on the source message, so the unique index holds
            moved = await table
                          .Where(x => x.GuildId == guildId
                                      && x.MessageId == fromMessageId
                                      && !table.Any(t => t.MessageId == toMessageId && t.Emote == x.Emote))
                          .Set(x => x.MessageId, toMessageId)
                          .Set(x => x.ChannelId, toChannelId)
                          .UpdateWithOutputAsync(static (_, inserted) => inserted);
        }

        if (moved.Length == 0)
            return [];

        var movedEmotes = moved.Select(x => x.Emote).ToHashSet(StringComparer.Ordinal);

        await WaitForLoadAsync();
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(fromMessageId, out var source))
            {
                var rest = source.Where(x => !movedEmotes.Contains(x.Emote)).ToArray();
                if (rest.Length == 0)
                    _cache.TryRemove(fromMessageId, out _);
                else
                    _cache[fromMessageId] = rest;
            }

            _cache[toMessageId] = _cache.TryGetValue(toMessageId, out var target)
                ? [..target.Where(x => !movedEmotes.Contains(x.Emote)), ..moved]
                : moved;
        }

        return moved.Select(x => x.Emote.ToIEmote()).ToList();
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
        string[] deleted;
        await using (var ctx = _db.GetDbContext())
        {
            deleted = await ctx.GetTable<ReactionRoleV2>()
                               .Where(x => x.GuildId == guildId
                                            && x.MessageId == messageId
                                            && x.Emote == emote)
                               .DeleteWithOutputAsync(x => x.Emote);
        }

        if (deleted.Length == 0)
            return null;

        await WaitForLoadAsync();
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(messageId, out var list))
            {
                var rest = list.Where(x => x.Emote != emote).ToArray();
                if (rest.Length == 0)
                    _cache.TryRemove(messageId, out _);
                else
                    _cache[messageId] = rest;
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
        int updated;
        await using (var ctx = _db.GetDbContext())
        {
            updated = await ctx.GetTable<ReactionRoleV2>()
                               .Where(x => x.GuildId == guildId
                                            && x.MessageId == messageId
                                            && x.Emote == oldEmote)
                               .Set(x => x.Emote, newEmote)
                               .UpdateAsync();
        }

        if (updated == 0)
            return null;

        await WaitForLoadAsync();
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(messageId, out var list))
            {
                _cache[messageId] = list.Select(x => x.Emote == oldEmote ? WithEmote(x, newEmote) : x).ToArray();
            }
        }

        return oldEmote;
    }

    private static ReactionRoleV2 WithEmote(ReactionRoleV2 rero, string emote)
        => new()
        {
            Id = rero.Id,
            DateAdded = rero.DateAdded,
            GuildId = rero.GuildId,
            ChannelId = rero.ChannelId,
            MessageId = rero.MessageId,
            Emote = emote,
            RoleId = rero.RoleId,
            Group = rero.Group,
            LevelReq = rero.LevelReq
        };

    private readonly record struct ReactionEvent(
        bool Added,
        Cacheable<IUserMessage, ulong> Message,
        ulong ChannelId,
        ulong UserId,
        IEmote Emote);
}
