using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Modules.Utility.Common;
using NadekoBot.Db.Models;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;

namespace NadekoBot.Modules.Utility.Services;

[DiscordOnly]
public class StreamRoleService : IReadyExecutor, INService
{
    private readonly DbService _db;
    private readonly DiscordSocketClient _client;
    private readonly ShardData _shardData;
    private readonly ConcurrentDictionary<ulong, StreamRoleSettings> _guildSettings = new();
    private readonly StreamRoleWorker _worker;

    public StreamRoleService(DiscordSocketClient client, DbService db, ShardData shardData)
    {
        _db = db;
        _client = client;
        _shardData = shardData;
        _worker = new(GetVisibleGuild, GetActiveSettings, StopFromWorkerAsync, StreamRoleWorker.DefaultCallGap);
    }

    private Task OnPresenceUpdate(SocketUser user, SocketPresence? oldPresence, SocketPresence? newPresence)
    {
        // Discord sends one event for each server of the member
        if (user is SocketGuildUser { IsBot: false } guildUser
            && GetActiveSettings(guildUser.Guild.Id) is not null
            && StreamChanged(oldPresence?.Activities, newPresence?.Activities))
            _worker.TryQueueMember(guildUser.Guild.Id, guildUser.Id);

        return Task.CompletedTask;
    }

    private Task OnGuildAvailable(SocketGuild guild)
    {
        _worker.OnGuildAvailable(guild.Id);
        return Task.CompletedTask;
    }

    // an unavailable server has no roles in the cache, which must not look like a deleted stream role
    private IGuild? GetVisibleGuild(ulong guildId)
        => _client.GetGuild(guildId) is { IsConnected: true } guild ? guild : null;

    // keyword and list commands also cache the settings of servers where the feature is off
    private StreamRoleSettings? GetActiveSettings(ulong guildId)
        => _guildSettings.TryGetValue(guildId, out var setting) && setting.Enabled ? setting : null;

    public static StreamingGame? GetStream(IReadOnlyCollection<IActivity>? activities)
    {
        if (activities is null)
            return null;

        foreach (var activity in activities)
        {
            if (activity is StreamingGame sg)
                return sg;
        }

        return null;
    }

    // the number of activities often stays the same when a stream replaces a game, so compare the streams
    public static bool StreamChanged(IReadOnlyCollection<IActivity>? before, IReadOnlyCollection<IActivity>? after)
    {
        var oldStream = GetStream(before);
        var newStream = GetStream(after);

        if (oldStream is null || newStream is null)
            return oldStream != newStream;

        return !string.Equals(oldStream.Name, newStream.Name, StringComparison.Ordinal)
               || !string.Equals(oldStream.Url, newStream.Url, StringComparison.Ordinal);
    }

    public async Task OnReadyAsync()
    {
        // a command can cache newer settings before this load ends
        foreach (var setting in await LoadSettingsAsync())
            _guildSettings.TryAdd(setting.GuildId, setting);

        _client.PresenceUpdated += OnPresenceUpdate;
        _client.GuildAvailable += OnGuildAvailable;

        _ = _worker.RunAsync();

        foreach (var (guildId, _) in _guildSettings)
            _worker.RequestRescan(guildId, StreamRoleRescan.FromAndStreamRoleMembers);
    }

    public async Task<List<StreamRoleSettings>> LoadSettingsAsync()
    {
        await using var uow = _db.GetDbContext();
        return await uow.GetTable<StreamRoleSettings>()
            .Where(Queries.GuildOnShard<StreamRoleSettings>(x => x.GuildId, _shardData.TotalShards, _shardData.ShardId))
            .Where(x => x.Enabled)
            .LoadWith(x => x.Whitelist)
            .LoadWith(x => x.Blacklist)
            .ToListAsyncLinqToDB();
    }

    /// <summary>
    ///     Adds or removes a user from a blacklist or a whitelist in the specified guild.
    /// </summary>
    /// <param name="listType">List type</param>
    /// <param name="guild">Guild</param>
    /// <param name="action">Add or rem action</param>
    /// <param name="userId">User's Id</param>
    /// <param name="userName">User's name</param>
    /// <returns>Whether the operation was successful</returns>
    public async Task<bool> ApplyListAction(
        StreamRoleListType listType,
        IGuild guild,
        AddRemove action,
        ulong userId,
        string userName)
    {
        ArgumentNullException.ThrowIfNull(userName, nameof(userName));

        var success = false;
        await using (var uow = _db.GetDbContext())
        {
            // deleted before loading, so every duplicate row goes and the loaded lists are already correct
            if (action == AddRemove.Rem)
            {
                var guildId = guild.Id;
                var deleted = listType == StreamRoleListType.Whitelist
                    ? await uow.GetTable<StreamRoleWhitelistedUser>()
                        .Where(x => x.UserId == userId && x.StreamRoleSettings.GuildId == guildId)
                        .DeleteAsync()
                    : await uow.GetTable<StreamRoleBlacklistedUser>()
                        .Where(x => x.UserId == userId && x.StreamRoleSettings.GuildId == guildId)
                        .DeleteAsync();

                success = deleted > 0;
            }

            var streamRoleSettings = await uow.GetOrCreateStreamRoleSettings(guild.Id);

            if (action == AddRemove.Add)
            {
                success = listType == StreamRoleListType.Whitelist
                    ? streamRoleSettings.Whitelist.Add(new()
                    {
                        UserId = userId,
                        Username = userName
                    })
                    : streamRoleSettings.Blacklist.Add(new()
                    {
                        UserId = userId,
                        Username = userName
                    });
            }

            await uow.SaveChangesAsync();
            UpdateCache(guild.Id, streamRoleSettings);
        }

        if (success)
            _worker.RequestRescan(guild.Id, StreamRoleRescan.FromAndStreamRoleMembers);

        return success;
    }

    /// <summary>
    ///     Sets keyword on a guild and updates the cache.
    /// </summary>
    /// <param name="guild">Guild Id</param>
    /// <param name="keyword">Keyword to set</param>
    /// <returns>The keyword set</returns>
    public async Task<string?> SetKeyword(IGuild guild, string? keyword)
    {
        keyword = keyword?.Trim().ToLowerInvariant();

        await using (var uow = _db.GetDbContext())
        {
            var streamRoleSettings = await uow.GetOrCreateStreamRoleSettings(guild.Id);

            streamRoleSettings.Keyword = keyword;
            await uow.SaveChangesAsync();
            UpdateCache(guild.Id, streamRoleSettings);
        }

        _worker.RequestRescan(guild.Id, StreamRoleRescan.FromAndStreamRoleMembers);
        return keyword;
    }

    /// <summary>
    ///     Gets the currently set keyword on a guild.
    /// </summary>
    /// <param name="guildId">Guild Id</param>
    /// <returns>The keyword set</returns>
    public async Task<string> GetKeyword(ulong guildId)
    {
        if (_guildSettings.TryGetValue(guildId, out var outSetting))
            return outSetting.Keyword;

        StreamRoleSettings setting;
        await using (var uow = _db.GetDbContext())
        {
            setting = await uow.GetOrCreateStreamRoleSettings(guildId);
        }

        UpdateCache(guildId, setting);

        return setting.Keyword;
    }

    /// <summary>
    ///     Sets the role to monitor, and a role to which to add to
    ///     the user who starts streaming in the monitored role.
    /// </summary>
    /// <param name="fromRole">Role to monitor</param>
    /// <param name="addRole">Role to add to the user</param>
    public async Task SetStreamRole(IRole fromRole, IRole addRole)
    {
        ArgumentNullException.ThrowIfNull(fromRole, nameof(fromRole));
        ArgumentNullException.ThrowIfNull(addRole, nameof(addRole));

        StreamRoleSettings setting;
        await using (var uow = _db.GetDbContext())
        {
            var streamRoleSettings = await uow.GetOrCreateStreamRoleSettings(fromRole.Guild.Id);

            streamRoleSettings.Enabled = true;
            streamRoleSettings.AddRoleId = addRole.Id;
            streamRoleSettings.FromRoleId = fromRole.Id;

            setting = streamRoleSettings;
            await uow.SaveChangesAsync();
        }

        UpdateCache(fromRole.Guild.Id, setting);

        _worker.RequestRescan(fromRole.Guild.Id, StreamRoleRescan.FromRoleMembers);
    }

    /// <summary>
    ///     Stops the stream role feature on the specified guild.
    /// </summary>
    /// <param name="guild">Guild</param>
    /// <param name="cleanup">Whether to take the stream role from its members in the background</param>
    public async Task StopStreamRole(IGuild guild, bool cleanup = false)
    {
        var guildId = guild.Id;
        await using (var uow = _db.GetDbContext())
        {
            await DisableAsync(uow.GetTable<StreamRoleSettings>().Where(x => x.GuildId == guildId));
        }

        if (_guildSettings.TryRemove(guildId, out var setting) && cleanup && setting.AddRoleId != 0)
            _worker.RequestCleanup(guildId, setting.AddRoleId);
    }

    private async Task StopFromWorkerAsync(ulong guildId, ulong addRoleId)
    {
        // the cache entry goes first, so the other members of the server cause no more calls and no second stop
        if (GetActiveSettings(guildId) is not { } setting
            || setting.AddRoleId != addRoleId
            || !((ICollection<KeyValuePair<ulong, StreamRoleSettings>>)_guildSettings).Remove(new(guildId, setting)))
            return;

        // an admin can set another role at the same time, and that role stays on
        await using var uow = _db.GetDbContext();
        await DisableAsync(uow.GetTable<StreamRoleSettings>()
            .Where(x => x.GuildId == guildId && x.AddRoleId == addRoleId));
    }

    private static Task<int> DisableAsync(IQueryable<StreamRoleSettings> rows)
        => rows
            .Set(x => x.Enabled, false)
            .Set(x => x.AddRoleId, 0ul)
            .Set(x => x.FromRoleId, 0ul)
            .UpdateAsync();

    private void UpdateCache(ulong guildId, StreamRoleSettings setting)
        => _guildSettings.AddOrUpdate(guildId, _ => setting, (_, _) => setting);
}