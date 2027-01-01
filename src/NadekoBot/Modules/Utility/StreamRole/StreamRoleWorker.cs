using System.Net;
using System.Threading.Channels;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.Utility.Services;

public enum StreamRoleRescan
{
    CleanupOnly,
    FromRoleMembers,
    FromAndStreamRoleMembers
}

public sealed class StreamRoleWorker
{
    // one server always goes to one lane, so the calls for a member run in order and a slow server blocks only its lane
    public const int LANES = 4;

    // 1,000 members for each shard in total, the same as the auto-assign role queue
    public const int LANE_CAPACITY = 250;

    // one call each second on 32 shards is 32 of the 50 requests that the shards share, also when all of them start
    public static readonly TimeSpan DefaultCallGap = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan _callTimeout = TimeSpan.FromSeconds(30);

    private static readonly QueueDropWarning _dropWarning = new("stream role");

    private readonly Func<ulong, IGuild?> _getGuild;
    private readonly Func<ulong, StreamRoleSettings?> _getSettings;
    private readonly Func<ulong, ulong, Task> _stopFeature;
    private readonly TimeSpan _callGap;

    private readonly Lane[] _lanes = new Lane[LANES];
    private readonly ConcurrentDictionary<MemberKey, bool> _waitingMembers = new();

    private readonly Lock _rescanLock = new();
    private readonly Dictionary<ulong, StreamRoleRescan> _waitingRescans = new();

    // an entry stays until its walk ends, so a server that becomes unavailable gets its cleanup later
    private readonly ConcurrentDictionary<CleanupKey, bool> _cleanups = new();

    private readonly Lock _callLock = new();
    private long _nextCallAt;

    /// <param name="getGuild">Gives the cached server, or null while the bot cannot see it</param>
    /// <param name="getSettings">Gives the current settings, or null when the feature is off</param>
    /// <param name="stopFeature">Turns the feature off in a server (first id) for a stream role (second id)</param>
    /// <param name="callGap">The shortest time between two role calls</param>
    public StreamRoleWorker(
        Func<ulong, IGuild?> getGuild,
        Func<ulong, StreamRoleSettings?> getSettings,
        Func<ulong, ulong, Task> stopFeature,
        TimeSpan callGap)
    {
        _getGuild = getGuild;
        _getSettings = getSettings;
        _stopFeature = stopFeature;
        _callGap = callGap;

        for (var i = 0; i < LANES; i++)
            _lanes[i] = new();
    }

    public Task RunAsync(CancellationToken cancel = default)
        => Task.WhenAll(_lanes.Select(lane => Task.Run(() => RunLaneAsync(lane, cancel), cancel)));

    public bool TryQueueMember(ulong guildId, ulong userId)
    {
        var key = new MemberKey(guildId, userId);
        if (!_waitingMembers.TryAdd(key, true))
            return false;

        var lane = GetLane(guildId);
        if (!lane.Members.Writer.TryWrite(key))
        {
            _waitingMembers.TryRemove(key, out _);
            _dropWarning.Dropped();
            return false;
        }

        lane.Wake.Writer.TryWrite(true);
        return true;
    }

    // a rescan waits as one entry for each server and reads its members only when it runs, so it needs no queue space
    public void RequestRescan(ulong guildId, StreamRoleRescan scope)
    {
        lock (_rescanLock)
        {
            if (_waitingRescans.TryGetValue(guildId, out var waiting))
            {
                if (scope > waiting)
                    _waitingRescans[guildId] = scope;

                return;
            }

            _waitingRescans.Add(guildId, scope);
        }

        var lane = GetLane(guildId);
        lane.Rescans.Writer.TryWrite(guildId);
        lane.Wake.Writer.TryWrite(true);
    }

    public void RequestCleanup(ulong guildId, ulong roleId)
    {
        _cleanups[new(guildId, roleId)] = true;
        RequestRescan(guildId, StreamRoleRescan.CleanupOnly);
    }

    // work for an unavailable server is skipped, so the server gets a full rescan when it is back
    public void OnGuildAvailable(ulong guildId)
    {
        if (_getSettings(guildId) is not null || GetCleanups(guildId).Count > 0)
            RequestRescan(guildId, StreamRoleRescan.FromAndStreamRoleMembers);
    }

    private Lane GetLane(ulong guildId)
        => _lanes[(uint)HashCode.Combine(guildId) % LANES];

    private List<CleanupKey> GetCleanups(ulong guildId)
        => _cleanups.Select(x => x.Key).Where(x => x.GuildId == guildId).ToList();

    private async Task RunLaneAsync(Lane lane, CancellationToken cancel)
    {
        await foreach (var _ in lane.Wake.Reader.ReadAllAsync(cancel))
        {
            await HandleQueuedMembersAsync(lane, cancel);

            while (lane.Rescans.Reader.TryRead(out var guildId))
            {
                try
                {
                    await RescanAsync(lane, guildId, cancel);
                }
                catch (Exception ex) when (!cancel.IsCancellationRequested)
                {
                    Log.Warning(ex, "Error in the stream role rescan of server {GuildId}", guildId);
                }

                await HandleQueuedMembersAsync(lane, cancel);
            }
        }
    }

    private async Task HandleQueuedMembersAsync(Lane lane, CancellationToken cancel)
    {
        while (lane.Members.Reader.TryRead(out var key))
        {
            // removed before the state is read, so a change from now on queues the member again
            _waitingMembers.TryRemove(key, out _);
            await HandleMemberAsync(key.GuildId, key.UserId, null, cancel);
        }
    }

    private async Task RescanAsync(Lane lane, ulong guildId, CancellationToken cancel)
    {
        StreamRoleRescan scope;
        lock (_rescanLock)
        {
            _waitingRescans.Remove(guildId, out scope);
        }

        foreach (var cleanup in GetCleanups(guildId))
            await CleanupAsync(lane, cleanup, cancel);

        if (scope == StreamRoleRescan.CleanupOnly || _getSettings(guildId) is not { } setting)
            return;

        var userIds = await GetMemberIdsAsync(guildId,
            setting.FromRoleId,
            scope == StreamRoleRescan.FromAndStreamRoleMembers ? setting.AddRoleId : setting.FromRoleId);

        foreach (var userId in userIds)
        {
            // stream changes go first, because a rescan can take minutes
            await HandleQueuedMembersAsync(lane, cancel);

            if (_getSettings(guildId) is null)
                return;

            await HandleMemberAsync(guildId, userId, null, cancel);
        }
    }

    private async Task CleanupAsync(Lane lane, CleanupKey cleanup, CancellationToken cancel)
    {
        foreach (var userId in await GetMemberIdsAsync(cleanup.GuildId, cleanup.RoleId, cleanup.RoleId))
        {
            await HandleQueuedMembersAsync(lane, cancel);

            if (!_cleanups.ContainsKey(cleanup))
                return;

            await HandleMemberAsync(cleanup.GuildId, userId, cleanup, cancel);
        }

        if (_getGuild(cleanup.GuildId) is null)
            return;

        lock (_rescanLock)
        {
            // the server was possibly unavailable during a part of this walk, so the waiting rescan does the cleanup again
            if (!_waitingRescans.ContainsKey(cleanup.GuildId))
                _cleanups.TryRemove(cleanup, out _);
        }
    }

    private async Task<List<ulong>> GetMemberIdsAsync(ulong guildId, ulong roleId, ulong otherRoleId)
    {
        if (_getGuild(guildId) is not { } guild)
            return [];

        var users = await guild.GetUsersAsync(CacheMode.CacheOnly);
        return users
            .Where(x => x.RoleIds.Contains(roleId) || x.RoleIds.Contains(otherRoleId))
            .Select(x => x.Id)
            .ToList();
    }

    private async Task HandleMemberAsync(ulong guildId, ulong userId, CleanupKey? cleanup, CancellationToken cancel)
    {
        try
        {
            if (await GetRoleChangeAsync(guildId, userId, cleanup) is null)
                return;

            await WaitForCallAsync(cancel);

            // the member, the roles and the settings can change during the wait
            if (await GetRoleChangeAsync(guildId, userId, cleanup) is not { } change)
                return;

            await ChangeRoleAsync(guildId, change, cleanup);

            // the gateway updates the cached roles after the answer, so the next check must not come at once
            await Task.Delay(_callGap, cancel);
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            Log.Warning(ex, "Error in the stream role of member {UserId} in server {GuildId}", userId, guildId);
        }
    }

    private async Task<RoleChange?> GetRoleChangeAsync(ulong guildId, ulong userId, CleanupKey? cleanup)
    {
        if (_getGuild(guildId) is not { } guild
            || await guild.GetUserAsync(userId, CacheMode.CacheOnly) is not { } user)
            return null;

        var setting = _getSettings(guildId);

        ulong roleId;
        bool shouldHave;
        if (cleanup is { } c)
        {
            if (setting?.AddRoleId == c.RoleId)
            {
                // the server uses the role again, so only the members who do not qualify lose it
                if (_cleanups.TryRemove(c, out _))
                    RequestRescan(guildId, StreamRoleRescan.FromAndStreamRoleMembers);

                return null;
            }

            roleId = c.RoleId;
            shouldHave = false;
        }
        else
        {
            if (setting is null || user.IsBot)
                return null;

            roleId = setting.AddRoleId;
            shouldHave = ShouldHaveRole(user, setting);
        }

        if (user.RoleIds.Contains(roleId) == shouldHave)
            return null;

        if (guild.GetRole(roleId) is not { } role)
        {
            if (cleanup is null)
            {
                Log.Warning("Stream role {RoleId} no longer exists in server {GuildId}. Stopping the feature",
                    roleId,
                    guildId);
                await _stopFeature(guildId, roleId);
            }

            return null;
        }

        return await CanAssignAsync(guild, role)
            ? new RoleChange(user, role, shouldHave)
            : null;
    }

    private static bool ShouldHaveRole(IGuildUser user, StreamRoleSettings setting)
        => user.RoleIds.Contains(setting.FromRoleId)
           && setting.Blacklist.All(x => x.UserId != user.Id)
           && user.Activities.Any(a => a is StreamingGame
                                       && (string.IsNullOrWhiteSpace(setting.Keyword)
                                           || a.Name.Contains(setting.Keyword,
                                               StringComparison.InvariantCultureIgnoreCase)
                                           || setting.Whitelist.Any(x => x.UserId == user.Id)));

    // a 403 counts toward the ip block, so the bot calls only for a role which the cache shows it can assign
    private static async Task<bool> CanAssignAsync(IGuild guild, IRole role)
        => await guild.GetCurrentUserAsync(CacheMode.CacheOnly) is { } bot
           && bot.GuildPermissions.ManageRoles
           && role.Id != guild.Id
           && !role.IsManaged
           && role.Position < bot.Hierarchy;

    private async Task ChangeRoleAsync(ulong guildId, RoleChange change, CleanupKey? cleanup)
    {
        var (user, role, add) = change;

        using var cts = new CancellationTokenSource(_callTimeout);
        var options = new RequestOptions { CancelToken = cts.Token };

        try
        {
            if (add)
                await user.AddRoleAsync(role.Id, options);
            else
                await user.RemoveRoleAsync(role.Id, options);

            Log.Information("{Action} the stream role of {User} in server {GuildId}",
                add ? "Added" : "Removed",
                user.ToString(),
                guildId);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden
                                       || ex.DiscordCode == DiscordErrorCode.UnknownRole)
        {
            Log.Warning(ex,
                "Discord refused stream role {RoleId} in server {GuildId}, so the bot stops changing it",
                role.Id,
                guildId);

            if (cleanup is { } c)
                _cleanups.TryRemove(c, out _);
            else
                await _stopFeature(guildId, role.Id);
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "Failed to change the stream role of member {UserId} in server {GuildId}",
                user.Id,
                guildId);
        }
    }

    private Task WaitForCallAsync(CancellationToken cancel)
    {
        long wait;
        lock (_callLock)
        {
            var now = Environment.TickCount64;
            var callAt = Math.Max(now, _nextCallAt);
            _nextCallAt = callAt + (long)_callGap.TotalMilliseconds;
            wait = callAt - now;
        }

        return wait == 0
            ? Task.CompletedTask
            : Task.Delay(TimeSpan.FromMilliseconds(wait), cancel);
    }

    private sealed class Lane
    {
        public Channel<MemberKey> Members { get; } = Channel.CreateBounded<MemberKey>(
            new BoundedChannelOptions(LANE_CAPACITY)
            {
                // TryWrite then returns false on a full queue
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

        // holds each server at most once, see RequestRescan
        public Channel<ulong> Rescans { get; } = Channel.CreateUnbounded<ulong>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        public Channel<bool> Wake { get; } = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false
            });
    }

    private readonly record struct MemberKey(ulong GuildId, ulong UserId);

    private readonly record struct CleanupKey(ulong GuildId, ulong RoleId);

    private readonly record struct RoleChange(IGuildUser User, IRole Role, bool Add);
}
