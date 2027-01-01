using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using System.Data.Common;
using System.Net;
using System.Runtime.ExceptionServices;

namespace NadekoBot.Modules.Administration.Services;

public enum MuteType
{
    Voice,
    Chat,
    All
}

public sealed class MuteService : INService, IReadyExecutor, IMemberLinkExecutor
{
    private const string DEFAULT_MUTE_ROLE_NAME = "nadeko-mute";

    private static readonly TimeSpan _maxTimerDuration = TimeSpan.FromDays(20);
    private static readonly TimeSpan _loopRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _actionCooldown = TimeSpan.FromMilliseconds(500);

    // One server with a full rate limit must not hold up the timers of the others.
    private static readonly TimeSpan _unmuteTimeout = TimeSpan.FromSeconds(30);

    private static readonly OverwritePermissions _denyOverwrite = new(addReactions: PermValue.Deny,
        sendMessages: PermValue.Deny,
        sendMessagesInThreads: PermValue.Deny,
        attachFiles: PermValue.Deny);

    public event Action<IGuildUser, IUser, MuteType, string> UserMuted = delegate { };
    public event Action<IGuildUser, IUser, MuteType, string> UserUnmuted = delegate { };

    private ConcurrentDictionary<ulong, ulong> _guildMuteRoles = new();
    private ConcurrentDictionary<ulong, string> _legacyMuteRoleNames = new();
    private ConcurrentDictionary<ulong, ConcurrentHashSet<ulong>> _mutedUsers = new();

    private TaskCompletionSource<bool> _unmuteWake = new();
    private TaskCompletionSource<bool> _unbanWake = new();

    private readonly DiscordSocketClient _client;
    private readonly DbService _db;
    private readonly IMessageSenderService _sender;
    private readonly ShardData _shardData;

    public MuteService(DiscordSocketClient client, DbService db, IMessageSenderService sender, ShardData shardData)
    {
        _client = client;
        _db = db;
        _sender = sender;
        _shardData = shardData;

        UserMuted += OnUserMuted;
        UserUnmuted += OnUserUnmuted;
        _client.UserUnbanned += OnUserUnbanned;
    }

    public Task OnMemberLinkedAsync(ulong fluxerId, ulong discordId)
    {
        foreach (var muted in _mutedUsers.Values)
        {
            if (muted.TryRemove(fluxerId))
                muted.Add(discordId);
        }

        return Task.CompletedTask;
    }

    private Task OnUserUnbanned(SocketUser user, SocketGuild guild)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var guildId = guild.Id;
                var userId = user.Id;
                await using (var uow = _db.GetDbContext())
                {
                    var hasTimer = await uow.GetTable<UnbanTimer>()
                                            .AnyAsyncLinqToDB(x => x.GuildId == guildId && x.UserId == userId);
                    if (!hasTimer)
                        return;
                }

                // the event can arrive after a new timed ban of the same user, which must keep its timer
                if (await guild.GetBanAsync(userId) is not null)
                    return;

                await ClearUnbanTimersAsync(guildId, [userId]);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to clear the unban timer of user {UserId}", user.Id);
            }
        });

        return Task.CompletedTask;
    }

    public async Task BanAsync(IGuild guild, ulong userId, int pruneDays, string? reason)
    {
        await guild.AddBanAsync(userId, pruneDays, reason);
        await ClearUnbanTimersAsync(guild.Id, [userId]);
    }

    public async Task ClearUnbanTimersAsync(ulong guildId, IReadOnlyCollection<ulong> userIds)
    {
        if (userIds.Count == 0)
            return;

        await using var uow = _db.GetDbContext();
        await uow.GetTable<UnbanTimer>()
                 .Where(x => x.GuildId == guildId && userIds.Contains(x.UserId))
                 .DeleteAsync();
    }

    private void OnUserMuted(IGuildUser user, IUser mod, MuteType type, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return;

        _ = Task.Run(() => SendMuteDmAsync(user,
            mod,
            $"You've been muted in {user.Guild} server",
            "Mute Type",
            type,
            reason));
    }

    private void OnUserUnmuted(IGuildUser user, IUser mod, MuteType type, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return;

        _ = Task.Run(() => SendMuteDmAsync(user,
            mod,
            $"You've been unmuted in {user.Guild} server",
            "Unmute Type",
            type,
            reason));
    }

    private async Task SendMuteDmAsync(
        IGuildUser user,
        IUser mod,
        string description,
        string typeLabel,
        MuteType type,
        string reason)
    {
        try
        {
            bool hideMod;
            await using (var uow = _db.GetDbContext())
            {
                hideMod = await uow.GetTable<HiddenWarnModGuild>().IsModHiddenAsync(user.GuildId);
            }

            var embed = _sender.CreateEmbed(user.GuildId)
                .WithDescription(description)
                .AddField(typeLabel, type.ToString());

            if (!hideMod)
                embed.AddField("Moderator", mod.ToString());

            embed.AddField("Reason", reason);

            await _sender.Response(user).Embed(embed).SendAsync();
        }
        catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
        {
            // the member has closed DMs
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "Unable to send the mute or unmute DM to user {UserId} in guild {GuildId}",
                user.Id,
                user.GuildId);
        }
    }

    private Task Client_UserJoined(IGuildUser usr)
    {
        if (_mutedUsers.TryGetValue(usr.Guild.Id, out var muted) && muted.Contains(usr.Id))
            _ = Task.Run(() => MuteChatInternalAsync(usr));

        return Task.CompletedTask;
    }

    public async Task SetMuteRoleAsync(ulong guildId, ulong roleId)
    {
        await using var uow = _db.GetDbContext();
        await uow.EnsureGuildConfigAsync(guildId);
        await uow.GetTable<GuildConfig>()
            .Where(x => x.GuildId == guildId)
            .Set(x => x.MuteRoleId, roleId)
            .Set(x => x.MuteRoleName, (string?)null)
            .UpdateAsync();

        _guildMuteRoles[guildId] = roleId;
        _legacyMuteRoleNames.TryRemove(guildId, out _);
    }

    public async Task MuteUser(IGuildUser usr, IUser mod, MuteType type = MuteType.All, string reason = "")
    {
        await ClearUnmuteTimerAsync(usr.GuildId, usr.Id, type);

        // a failure on one surface must not skip the other, or the mute is left half applied
        ExceptionDispatchInfo? chatError = null;
        var anySucceeded = false;

        if (type is MuteType.Chat or MuteType.All)
        {
            try
            {
                await MuteChatInternalAsync(usr);
                anySucceeded = true;
            }
            catch (Exception ex)
            {
                chatError = ExceptionDispatchInfo.Capture(ex);
            }
        }

        if (type is MuteType.Voice or MuteType.All)
            anySucceeded |= await MuteVoiceInternalAsync(usr);

        // On Fluxer the voice mute works outside of a voice channel too, so it does not tell that the mute is complete.
        if (chatError is not null && (!anySucceeded || FluxerIdMap.IsFluxer(usr.GuildId)))
            chatError.Throw();

        UserMuted(usr, mod, type, reason);
    }

    /// <summary>Throws when a part of the mute stays. The timers of the mute stay too in that case.</summary>
    public async Task UnmuteUser(IGuildUser usr, IUser mod, MuteType type = MuteType.All, string reason = "")
    {
        // A timer which comes while this runs belongs to a new mute, and must stay.
        var timerIds = await GetUnmuteTimerIdsInternalAsync(usr.GuildId, usr.Id, type);

        await UnmuteInternalAsync(usr, mod, type, reason, needsVoice: type == MuteType.Voice);

        if (timerIds.Length == 0)
            return;

        await using var uow = _db.GetDbContext();
        await uow.GetTable<UnmuteTimer>()
            .Where(x => timerIds.Contains(x.Id))
            .DeleteAsync();
    }

    private async Task UnmuteInternalAsync(
        IGuildUser usr,
        IUser mod,
        MuteType type,
        string reason,
        bool needsVoice,
        RequestOptions? options = null)
    {
        // a failure on one surface must not skip the other
        Exception? error = null;

        if (type is MuteType.Chat or MuteType.All)
            error = await UnmuteChatInternalAsync(usr, options);

        if (type is MuteType.Voice or MuteType.All)
        {
            var voiceError = await UnmuteVoiceInternalAsync(usr, options);

            // most members are not in a voice channel when their mute ends
            if (needsVoice || voiceError is not HttpException { DiscordCode: DiscordErrorCode.TargetUserNotInVoice })
                error ??= voiceError;
        }

        if (error is not null)
            ExceptionDispatchInfo.Throw(error);

        UserUnmuted(usr, mod, type, reason);
    }

    private async Task MuteChatInternalAsync(IGuildUser usr)
    {
        var muteRole = await GetMuteRole(usr.Guild);
        if (muteRole is null)
        {
            if (FluxerIdMap.IsFluxer(usr.GuildId))
                throw new InvalidOperationException("The server has no mute role, and the bot could not create one");

            return;
        }

        if (!usr.RoleIds.Contains(muteRole.Id))
            await usr.AddRoleAsync(muteRole);

        await using (var uow = _db.GetDbContext())
        {
            await uow.GetTable<MutedUserId>()
                .InsertOrUpdateAsync(() => new()
                    {
                        GuildId = usr.GuildId,
                        UserId = usr.Id
                    },
                    _ => new(),
                    () => new()
                    {
                        GuildId = usr.GuildId,
                        UserId = usr.Id
                    });
        }

        _mutedUsers.GetOrAdd(usr.GuildId, static _ => new()).Add(usr.Id);
    }

    private async Task<bool> MuteVoiceInternalAsync(IGuildUser usr)
    {
        try
        {
            await usr.ModifyAsync(x => x.Mute = true);
            return true;
        }
        catch
        {
            // user might not be in a voice channel
            return false;
        }
    }

    // After this, the bot does not mute the member again when they leave and join.
    private async Task ForgetMutedUserInternalAsync(ulong guildId, ulong usrId)
    {
        await using (var uow = _db.GetDbContext())
        {
            await uow.GetTable<MutedUserId>()
                .Where(x => x.GuildId == guildId && x.UserId == usrId)
                .DeleteAsync();
        }

        if (_mutedUsers.TryGetValue(guildId, out var muted))
            muted.TryRemove(usrId);
    }

    // Returns the error when the member still has the mute role.
    private async Task<Exception?> UnmuteChatInternalAsync(IGuildUser usr, RequestOptions? options)
    {
        await ForgetMutedUserInternalAsync(usr.GuildId, usr.Id);

        try
        {
            // not GetMuteRole: an error in the permissions of a channel must not leave the role on the member
            var muteRole = await ResolveMuteRoleInternalAsync(usr.Guild);
            if (muteRole is not null)
                await usr.RemoveRoleAsync(muteRole, options);

            return null;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            // the role or the member is gone
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // Returns the error when the member still has the voice mute.
    private async Task<Exception?> UnmuteVoiceInternalAsync(IGuildUser usr, RequestOptions? options)
    {
        // Only a member from REST tells if the server muted them, also outside of a voice channel.
        if (usr is not SocketGuildUser && !usr.IsMuted)
            return null;

        try
        {
            await usr.ModifyAsync(x => x.Mute = false, options);
            return null;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public async Task TimedMute(
        IGuildUser user,
        IUser mod,
        TimeSpan after,
        MuteType muteType = MuteType.All,
        string reason = "")
    {
        await MuteUser(user, mod, muteType, reason);

        var unmuteAt = DateTime.UtcNow + after;

        if (muteType is MuteType.Chat or MuteType.All)
            await SetUnmuteTimerAsync(user.GuildId, user.Id, MuteType.Chat, unmuteAt);

        if (muteType is MuteType.Voice or MuteType.All)
            await SetUnmuteTimerAsync(user.GuildId, user.Id, MuteType.Voice, unmuteAt);

        _unmuteWake.TrySetResult(true);
    }

    private async Task SetUnmuteTimerAsync(ulong guildId, ulong userId, MuteType surface, DateTime unmuteAt)
    {
        await using var uow = _db.GetDbContext();
        await uow.GetTable<UnmuteTimer>()
            .InsertOrUpdateAsync(() => new()
                {
                    GuildId = guildId,
                    UserId = userId,
                    UnmuteAt = unmuteAt,
                    Type = surface
                },
                _ => new()
                {
                    UnmuteAt = unmuteAt
                },
                () => new()
                {
                    GuildId = guildId,
                    UserId = userId,
                    Type = surface
                });
    }

    public async Task TimedBan(IGuild guild, ulong userId, TimeSpan after, string reason, int pruneDays)
    {
        await guild.AddBanAsync(userId, pruneDays, reason);

        var unbanAt = DateTime.UtcNow + after;
        await using (var uow = _db.GetDbContext())
        {
            await uow.GetTable<UnbanTimer>()
                .InsertOrUpdateAsync(() => new()
                    {
                        GuildId = guild.Id,
                        UserId = userId,
                        UnbanAt = unbanAt
                    },
                    _ => new()
                    {
                        UnbanAt = unbanAt
                    },
                    () => new()
                    {
                        GuildId = guild.Id,
                        UserId = userId
                    });
        }

        _unbanWake.TrySetResult(true);
    }

    public async Task<IRole?> GetMuteRole(IGuild guild)
    {
        ArgumentNullException.ThrowIfNull(guild);

        var muteRole = await ResolveMuteRoleInternalAsync(guild);
        if (muteRole is null)
            return null;

        foreach (var channel in await guild.GetTextChannelsAsync())
        {
            if (channel is IThreadChannel)
                continue;

            try
            {
                if (channel.PermissionOverwrites.Any(x => x.TargetId == muteRole.Id
                                                          && x.TargetType == PermissionTarget.Role))
                    continue;

                await channel.AddPermissionOverwriteAsync(muteRole, _denyOverwrite);
                await Task.Delay(200);
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.MissingPermissions)
            {
                Log.Error(ex, "Error initializing mute role in guild {GuildId}: {Message}", guild.Id, ex.Message);
                break;
            }
        }

        return muteRole;
    }

    private async Task<IRole?> ResolveMuteRoleInternalAsync(IGuild guild)
    {
        if (_guildMuteRoles.TryGetValue(guild.Id, out var roleId))
        {
            var byId = guild.GetRole(roleId);
            if (byId is not null)
                return byId;
        }

        var hasLegacyName = _legacyMuteRoleNames.TryGetValue(guild.Id, out var legacyName);
        if (hasLegacyName && FindRoleByName(guild, legacyName!) is { } byName)
        {
            await SetMuteRoleAsync(guild.Id, byName.Id);
            return byName;
        }

        try
        {
            var created = await guild.CreateRoleAsync(hasLegacyName ? legacyName! : DEFAULT_MUTE_ROLE_NAME,
                isMentionable: false);
            await SetMuteRoleAsync(guild.Id, created.Id);
            return created;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to create mute role for guild {GuildId}", guild.Id);
            return null;
        }
    }

    // Role names aren't unique, so prefer the lowest one to keep a squatted higher role from winning.
    public static IRole? FindRoleByName(IGuild guild, string name)
    {
        IRole? found = null;
        foreach (var role in guild.Roles)
        {
            if (!string.Equals(role.Name, name, StringComparison.InvariantCultureIgnoreCase))
                continue;

            if (found is null || role.Position < found.Position)
                found = role;
        }

        return found;
    }

    private async Task ClearUnmuteTimerAsync(ulong guildId, ulong userId, MuteType type)
    {
        await using var uow = _db.GetDbContext();
        var query = uow.GetTable<UnmuteTimer>()
            .Where(x => x.GuildId == guildId && x.UserId == userId);

        if (type != MuteType.All)
            query = query.Where(x => x.Type == type);

        await query.DeleteAsync();
    }

    private async Task<int[]> GetUnmuteTimerIdsInternalAsync(ulong guildId, ulong userId, MuteType type)
    {
        await using var uow = _db.GetDbContext();
        return await uow.GetTable<UnmuteTimer>()
            .Where(x => x.GuildId == guildId && x.UserId == userId && (type == MuteType.All || x.Type == type))
            .Select(x => x.Id)
            .ToArrayAsyncLinqToDB();
    }

    public async Task OnReadyAsync()
    {
        await using (var uow = _db.GetDbContext())
        {
            var configs = await uow.GetTable<GuildConfig>()
                .Where(Queries.GuildOnShard<GuildConfig>(x => x.GuildId, _shardData.TotalShards, _shardData.ShardId))
                .Where(x => x.MuteRoleId != null || x.MuteRoleName != null)
                .Select(x => new
                {
                    x.GuildId,
                    x.MuteRoleId,
                    x.MuteRoleName
                })
                .ToListAsyncLinqToDB();

            _guildMuteRoles = configs.Where(x => x.MuteRoleId is not null)
                .ToDictionary(x => x.GuildId, x => x.MuteRoleId!.Value)
                .ToConcurrent();

            _legacyMuteRoleNames = configs.Where(x => x.MuteRoleId is null && x.MuteRoleName is not null)
                .ToDictionary(x => x.GuildId, x => x.MuteRoleName!)
                .ToConcurrent();

            _mutedUsers = await uow.GetTable<MutedUserId>()
                .Where(Queries.GuildOnShard<MutedUserId>(x => x.GuildId, _shardData.TotalShards, _shardData.ShardId))
                .ToListAsyncLinqToDB()
                .Pipe(x => x.GroupBy(m => m.GuildId)
                    .ToDictionary(g => g.Key, g => new ConcurrentHashSet<ulong>(g.Select(m => m.UserId)))
                    .ToConcurrent());
        }

        _client.UserJoined += Client_UserJoined;

        _ = Task.Run(BackfillMuteRoleIdsInternalAsync);
        _ = Task.Run(UnmuteLoopInternalAsync);
        _ = Task.Run(UnbanLoopInternalAsync);
    }

    private async Task BackfillMuteRoleIdsInternalAsync()
    {
        foreach (var (guildId, name) in _legacyMuteRoleNames)
        {
            try
            {
                var guild = _client.GetGuild(guildId);
                if (guild is null)
                    continue;

                if (FindRoleByName(guild, name) is not { } role)
                    continue;

                await SetMuteRoleAsync(guildId, role.Id);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to backfill mute role id for guild {GuildId}", guildId);
            }
        }
    }

    /// <summary>Ends a timed mute, or gives its timer a later try when the reason of the failure can go away.</summary>
    public async Task RunUnmuteTimerAsync(IGuild? guild, UnmuteTimer timer, DateTime cutoff)
    {
        await using var uow = _db.GetDbContext();

        // UnmuteAt <= cutoff keeps a timer which a new timed mute set while the bot worked.
        var row = uow.GetTable<UnmuteTimer>().Where(x => x.Id == timer.Id && x.UnmuteAt <= cutoff);

        // The timers before this one took time, and a moderator can mute or unmute the member meanwhile.
        if (!await row.AnyAsyncLinqToDB())
            return;

        var retry = await TryUnmuteInternalAsync(guild, timer);
        if (!retry)
        {
            await row.DeleteAsync();
            return;
        }

        var retryAt = DateTime.UtcNow + TimedAction.RetryDelay;
        await row.Set(x => x.UnmuteAt, retryAt).UpdateAsync();
    }

    // Returns true when the unmute can work later.
    private async Task<bool> TryUnmuteInternalAsync(IGuild? guild, UnmuteTimer timer)
    {
        if (guild is SocketGuild { IsConnected: false })
            return true;

        using var cts = new CancellationTokenSource(_unmuteTimeout);
        var options = new RequestOptions { CancelToken = cts.Token };
        try
        {
            // The bot does not download all members, so a member who is not cached comes from REST.
            var usr = guild is null ? null : await guild.GetUserAsync(timer.UserId, options: options);
            if (usr is null)
            {
                // the bot or the member left the server, and the roles of the member went with them
                if (timer.Type is MuteType.Chat or MuteType.All)
                    await ForgetMutedUserInternalAsync(timer.GuildId, timer.UserId);

                return false;
            }

            await UnmuteInternalAsync(usr,
                _client.CurrentUser,
                timer.Type,
                "Timed mute expired",
                needsVoice: false,
                options);
            return false;
        }
        // an error of the database goes to the loop, which starts again with the same timer
        catch (Exception ex) when (ex is not DbException)
        {
            var retry = TimedAction.ShouldRetry(ex);
            Log.Warning("Couldn't unmute user {UserId} in guild {GuildId} (retry: {Retry}): {ErrorMessage}",
                timer.UserId,
                timer.GuildId,
                retry,
                ex.Message);
            return retry;
        }
    }

    private async Task UnmuteLoopInternalAsync()
    {
        while (true)
        {
            try
            {
                _unmuteWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

                DateTime? nextAt;
                await using (var uow = _db.GetDbContext())
                {
                    nextAt = await uow.GetTable<UnmuteTimer>()
                        .Where(Queries.GuildOnShard<UnmuteTimer>(x => x.GuildId,
                            _shardData.TotalShards,
                            _shardData.ShardId))
                        .OrderBy(x => x.UnmuteAt)
                        .Select(x => (DateTime?)x.UnmuteAt)
                        .FirstOrDefaultAsyncLinqToDB();
                }

                if (nextAt is null)
                {
                    await _unmuteWake.Task;
                    continue;
                }

                var now = DateTime.UtcNow;
                if (nextAt.Value > now)
                {
                    var delay = nextAt.Value - now;
                    if (delay > _maxTimerDuration)
                        delay = _maxTimerDuration;

                    await Task.WhenAny(Task.Delay(delay), _unmuteWake.Task);
                    continue;
                }

                UnmuteTimer[] expired;
                await using (var uow = _db.GetDbContext())
                {
                    expired = await uow.GetTable<UnmuteTimer>()
                        .Where(Queries.GuildOnShard<UnmuteTimer>(x => x.GuildId,
                            _shardData.TotalShards,
                            _shardData.ShardId))
                        .Where(x => x.UnmuteAt <= now)
                        .ToArrayAsyncLinqToDB();
                }

                foreach (var timer in expired)
                {
                    await RunUnmuteTimerAsync(_client.GetGuild(timer.GuildId), timer, now);
                    await Task.Delay(_actionCooldown);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unexpected error in unmute loop");
                await Task.Delay(_loopRetryDelay);
            }
        }
    }

    // Returns true when the unban can work later.
    private async Task<bool> TryUnbanInternalAsync(UnbanTimer timer)
    {
        var guild = _client.GetGuild(timer.GuildId);
        if (guild is null)
            return false;

        if (!guild.IsConnected)
            return true;

        try
        {
            await guild.RemoveBanAsync(timer.UserId);
            return false;
        }
        catch (Exception ex)
        {
            var retry = TimedAction.ShouldRetry(ex);
            Log.Warning("Couldn't unban user {UserId} in guild {GuildId} (retry: {Retry}): {ErrorMessage}",
                timer.UserId,
                timer.GuildId,
                retry,
                ex.Message);
            return retry;
        }
    }

    // The row goes only after the unban, so a failed call cannot leave the member banned for good.
    private async Task FinishUnbanTimerInternalAsync(int id, DateTime cutoff, bool retry)
    {
        await using var uow = _db.GetDbContext();

        // UnbanAt <= cutoff keeps a timer which a new timed ban set while the bot worked.
        var row = uow.GetTable<UnbanTimer>().Where(x => x.Id == id && x.UnbanAt <= cutoff);
        if (!retry)
        {
            await row.DeleteAsync();
            return;
        }

        var retryAt = DateTime.UtcNow + TimedAction.RetryDelay;
        await row.Set(x => x.UnbanAt, retryAt).UpdateAsync();
    }

    private async Task UnbanLoopInternalAsync()
    {
        while (true)
        {
            try
            {
                _unbanWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

                DateTime? nextAt;
                await using (var uow = _db.GetDbContext())
                {
                    nextAt = await uow.GetTable<UnbanTimer>()
                        .Where(Queries.GuildOnShard<UnbanTimer>(x => x.GuildId,
                            _shardData.TotalShards,
                            _shardData.ShardId))
                        .OrderBy(x => x.UnbanAt)
                        .Select(x => (DateTime?)x.UnbanAt)
                        .FirstOrDefaultAsyncLinqToDB();
                }

                if (nextAt is null)
                {
                    await _unbanWake.Task;
                    continue;
                }

                var now = DateTime.UtcNow;
                if (nextAt.Value > now)
                {
                    var delay = nextAt.Value - now;
                    if (delay > _maxTimerDuration)
                        delay = _maxTimerDuration;

                    await Task.WhenAny(Task.Delay(delay), _unbanWake.Task);
                    continue;
                }

                UnbanTimer[] expired;
                await using (var uow = _db.GetDbContext())
                {
                    expired = await uow.GetTable<UnbanTimer>()
                        .Where(Queries.GuildOnShard<UnbanTimer>(x => x.GuildId,
                            _shardData.TotalShards,
                            _shardData.ShardId))
                        .Where(x => x.UnbanAt <= now)
                        .ToArrayAsyncLinqToDB();
                }

                foreach (var timer in expired)
                {
                    var retry = await TryUnbanInternalAsync(timer);
                    await FinishUnbanTimerInternalAsync(timer.Id, now, retry);
                    await Task.Delay(_actionCooldown);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unexpected error in unban loop");
                await Task.Delay(_loopRetryDelay);
            }
        }
    }
}
