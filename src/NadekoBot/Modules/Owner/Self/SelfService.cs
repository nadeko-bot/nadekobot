#nullable disable
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using System.Collections.Immutable;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace NadekoBot.Modules.Owner.Services;

/// <param name="Server">The id or the name of the server.</param>
/// <param name="IsFluxer">True when the owner typed the command on Fluxer.</param>
public readonly record struct GuildLeaveRequest(string Server, bool IsFluxer);

public sealed class SelfService : IExecNoCommand, IReadyExecutor, IMemberLinkExecutor, INService
{
    private readonly CommandHandler _cmdHandler;
    private readonly DbService _db;
    private readonly IBotStrings _strings;
    private readonly DiscordSocketClient _client;

    private readonly IBotCreds _creds;

    private ImmutableDictionary<ulong, IDMChannel> ownerChannels =
        new Dictionary<ulong, IDMChannel>().ToImmutableDictionary();

    private ConcurrentDictionary<ulong?, ConcurrentDictionary<int, Timer>> autoCommands = new();

    private readonly BotConfigService _bss;
    private readonly IPubSub _pubSub;
    private readonly IMessageSenderService _sender;
    private readonly CommandService _cmds;

    //keys
    private readonly TypedKey<GuildLeaveRequest> _guildLeaveKey;
    private readonly TypedKey<int> _autoCommandRemovedKey = new("autocommand.removed");

    public SelfService(
        DiscordSocketClient client,
        CommandHandler cmdHandler,
        DbService db,
        IBotStrings strings,
        IBotCreds creds,
        BotConfigService bss,
        IPubSub pubSub,
        IMessageSenderService sender,
        CommandService cmds)
    {
        _cmds = cmds;
        _cmdHandler = cmdHandler;
        _db = db;
        _strings = strings;
        _client = client;
        _creds = creds;
        _bss = bss;
        _pubSub = pubSub;
        _sender = sender;
        _guildLeaveKey = new("guild.leave");

        _pubSub.Sub(_guildLeaveKey,
            async request =>
            {
                var guildStr = request.Server.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(guildStr))
                    return;

                // Each platform can have a server with this name. Only an id tells which one the owner means.
                var matchesName = request.IsFluxer == _creds.IsFluxer();
                var server = _client.Guilds.FirstOrDefault(g => g.Id.ToString() == guildStr
                                                                || (matchesName && g.Name.Trim().ToUpperInvariant() == guildStr));
                if (server is null)
                    return;

                Log.Information("Owner requested server leave: {Name} [{GuildId}]", server.Name, server.Id);
                await server.LeaveAsync();
            });

        // The list shows the commands of all servers, so the timer can run on the other platform or on another shard.
        _pubSub.Sub(_autoCommandRemovedKey,
            id =>
            {
                foreach (var autos in autoCommands.Values)
                {
                    if (autos.TryRemove(id, out var timer))
                        timer.Change(Timeout.Infinite, Timeout.Infinite);
                }

                return default;
            });
    }

    public async Task OnReadyAsync()
    {
        await using var uow = _db.GetDbContext();

        autoCommands = uow.Set<AutoCommand>()
            .AsNoTracking()
            .Where(x => x.Interval >= MIN_AUTOCMD_INTERVAL)
            .AsEnumerable()
            .Where(static x =>
            {
                if (IsValidAutoCommandInterval(x.Interval))
                    return true;

                Log.Warning("Skipping auto command {Id}: its interval of {Interval} s is over the limit", x.Id, x.Interval);
                return false;
            })
            .Where(x => !IsStopCommandTimer(x))
            .GroupBy(x => x.GuildId)
            .ToDictionary(x => x.Key,
                y => y.ToDictionary(x => x.Id, TimerFromAutoCommand).ToConcurrent())
            .ToConcurrent();

        var startupCommands = uow.Set<AutoCommand>().AsNoTracking().Where(x => x.Interval == 0);
        foreach (var cmd in startupCommands)
        {
            try
            {
                await ExecuteCommand(cmd);
            }
            catch
            {
            }
        }

        // Each platform has its own owners and private messages.
        if (_client.ShardId != 0 && !_creds.IsFluxer())
            return;

        await LoadOwnerChannels();
    }

    public const int MIN_AUTOCMD_INTERVAL = 5;
    public const int MAX_AUTOCMD_INTERVAL_DAYS = 30;
    private const int MAX_AUTOCMD_INTERVAL = MAX_AUTOCMD_INTERVAL_DAYS * 24 * 60 * 60;

    public static bool IsValidAutoCommandInterval(int seconds)
        => seconds is >= MIN_AUTOCMD_INTERVAL and <= MAX_AUTOCMD_INTERVAL;

    private Timer TimerFromAutoCommand(AutoCommand x)
    {
        var interval = TimeSpan.FromSeconds(x.Interval);
        return new(async obj => await ExecuteCommand((AutoCommand)obj!), x, interval, interval);
    }

    // The name of the command in the text which stops or restarts the bot, or null.
    public string FindStopCommand(ulong? guildId, string text)
        => StopsBotAttribute.FindCommand(_cmds, _cmdHandler.GetPrefix(guildId), _client.CurrentUser.Id, text);

    private bool IsStopCommandTimer(AutoCommand cmd)
    {
        // Every shard loads all rows, but only the shard of the server knows its prefix.
        if (cmd.GuildId is not { } guildId
            || !IsOnThisShard(guildId)
            || FindStopCommand(guildId, cmd.CommandText) is not { } stopCommand)
            return false;

        LogStopCommand(cmd, stopCommand);
        return true;
    }

    private bool IsOnThisShard(ulong guildId)
        => Queries.IsOnShard(guildId, _creds.TotalShards, _client.ShardId);

    private static void LogStopCommand(AutoCommand cmd, string stopCommand)
        => Log.Warning("Skipping startup or auto command {Id} in server {GuildId}: {Command} stops or restarts the bot",
            cmd.Id,
            cmd.GuildId,
            stopCommand);

    private async Task ExecuteCommand(AutoCommand cmd)
    {
        try
        {
            if (cmd.GuildId is null)
                return;

            if (!IsOnThisShard(cmd.GuildId.Value))
                return;
            if (FindStopCommand(cmd.GuildId, cmd.CommandText) is { } stopCommand)
            {
                // A timer row has its warning from the load, and a tick must not repeat it.
                if (cmd.Interval == 0)
                    LogStopCommand(cmd, stopCommand);
                return;
            }
            await _cmdHandler.ExecuteExternal(cmd.GuildId, cmd.ChannelId, cmd.CommandText);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error in SelfService ExecuteCommand");
        }
    }

    public void AddNewAutoCommand(AutoCommand cmd)
    {
        if (cmd.Interval != 0 && !IsValidAutoCommandInterval(cmd.Interval))
            throw new ArgumentOutOfRangeException(nameof(cmd), cmd.Interval, "Auto command interval is out of range");

        using (var uow = _db.GetDbContext())
        {
            uow.Set<AutoCommand>().Add(cmd);
            uow.SaveChanges();
        }

        if (cmd.Interval >= 5)
        {
            var autos = autoCommands.GetOrAdd(cmd.GuildId, new ConcurrentDictionary<int, Timer>());
            autos.AddOrUpdate(cmd.Id,
                _ => TimerFromAutoCommand(cmd),
                (_, old) =>
                {
                    old.Change(Timeout.Infinite, Timeout.Infinite);
                    return TimerFromAutoCommand(cmd);
                });
        }
    }

    public IEnumerable<AutoCommand> GetStartupCommands()
    {
        using var uow = _db.GetDbContext();
        return uow.Set<AutoCommand>().AsNoTracking().Where(x => x.Interval == 0).OrderBy(x => x.Id).ToList();
    }

    public IEnumerable<AutoCommand> GetAutoCommands()
    {
        using var uow = _db.GetDbContext();
        return uow.Set<AutoCommand>().AsNoTracking().Where(x => x.Interval >= 5).OrderBy(x => x.Id).ToList();
    }

    // The author of a message has the Discord id now, and the old channel would not match it.
    public Task OnMemberLinkedAsync(ulong fluxerId, ulong discordId)
        => ownerChannels.ContainsKey(fluxerId) ? LoadOwnerChannels() : Task.CompletedTask;

    private async Task LoadOwnerChannels()
    {
        var channels = await _creds.OwnerIds.Select(async id =>
            {
                var user = _client.GetUser(id) ?? await _client.GetMissingFluxerUserAsync(id);
                if (user is null)
                    return null;

                try
                {
                    return await user.CreateDMChannelAsync();
                }
                catch (Exception)
                {
                    Log.Error("Unable to DM Owner {UserId} - please remove that id from the owner list", user.Id);
                    return null;
                }
            })
            .WhenAll();

        ownerChannels = channels.Where(x => x is not null)
            .ToDictionary(x => x.Recipient.Id, x => x)
            .ToImmutableDictionary();

        if (!ownerChannels.Any())
        {
            Log.Warning(
                "No owner channels created! Make sure you've specified the correct OwnerId in the creds.yml file and invited the bot to a Discord server");
        }
        else
        {
            Log.Information("Created {OwnerChannelCount} out of {TotalOwnerChannelCount} owner message channels",
                ownerChannels.Count,
                _creds.OwnerIds.Count);
        }
    }

    public Task LeaveGuild(string guildStr)
        => _pubSub.Pub(_guildLeaveKey, new(guildStr, _creds.IsFluxer()));

    // forwards dms
#nullable enable
    public async ValueTask ExecOnNoCommandAsync(IGuild? guild, IUserMessage msg)
#nullable disable
    {
        var bs = _bss.Data;
        if (msg.Channel is IDMChannel && (ownerChannels.Any() || bs.ForwardToChannel is not null))
        {
            var title = _strings.GetText(strs.dm_from) + $" [{msg.Author}]({msg.Author.Id})";

            var attachamentsTxt = _strings.GetText(strs.attachments);

            var toSend = msg.Content;

            if (msg.Attachments.Count > 0)
            {
                toSend += $"\n\n{Format.Code(attachamentsTxt)}:\n"
                          + string.Join("\n", msg.Attachments.Select(a => a.ProxyUrl));
            }

            if (bs.ForwardToChannel is ulong cid && _creds.Owns(cid))
            {
                try
                {
                    if (_client.GetChannel(cid) is ITextChannel ch)
                        await _sender.Response(ch).Confirm(title, toSend).SendAsync();
                }
                catch
                {
                    Log.Warning("Error forwarding message to the channel");
                }
            }
            else
            {
                var optOutIds = bs.ForwardOptOutOwnerIds;
                foreach (var ownerCh in ownerChannels.Values)
                {
                    if (ownerCh.Recipient.Id == msg.Author.Id)
                        continue;

                    if (optOutIds.Contains(ownerCh.Recipient.Id))
                        continue;

                    try
                    {
                        await _sender.Response(ownerCh).Confirm(title, toSend).SendAsync();
                    }
                    catch
                    {
                        Log.Warning("Can't contact owner with id {OwnerId}", ownerCh.Recipient.Id);
                    }
                }
            }
        }
    }

    public bool RemoveStartupCommand(int index, out AutoCommand cmd)
    {
        using var uow = _db.GetDbContext();
        cmd = uow.Set<AutoCommand>().AsNoTracking().Where(x => x.Interval == 0).Skip(index).FirstOrDefault();

        if (cmd is not null)
        {
            uow.Remove(cmd);
            uow.SaveChanges();
            return true;
        }

        return false;
    }

    public bool RemoveAutoCommand(int index, out AutoCommand cmd)
    {
        using var uow = _db.GetDbContext();
        cmd = uow.Set<AutoCommand>().AsNoTracking().Where(x => x.Interval >= 5).Skip(index).FirstOrDefault();

        if (cmd is not null)
        {
            uow.Remove(cmd);
            if (autoCommands.TryGetValue(cmd.GuildId, out var autos))
            {
                if (autos.TryRemove(cmd.Id, out var timer))
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            uow.SaveChanges();
            _ = _pubSub.Pub(_autoCommandRemovedKey, cmd.Id);
            return true;
        }

        return false;
    }

    public void ClearStartupCommands()
    {
        using var uow = _db.GetDbContext();
        var toRemove = uow.Set<AutoCommand>().AsNoTracking().Where(x => x.Interval == 0);

        uow.Set<AutoCommand>().RemoveRange(toRemove);
        uow.SaveChanges();
    }

    public bool ToggleForwardOptOut(ulong ownerId)
    {
        var isOptedOut = false;
        _bss.ModifyConfig(config =>
        {
            if (config.ForwardOptOutOwnerIds.Contains(ownerId))
            {
                config.ForwardOptOutOwnerIds.Remove(ownerId);
                isOptedOut = false;
            }
            else
            {
                config.ForwardOptOutOwnerIds.Add(ownerId);
                isOptedOut = true;
            }
        });

        return isOptedOut;
    }

    public bool ForwardToChannel(ulong? channelId)
    {
        var enabled = false;
        _bss.ModifyConfig(config =>
        {
            if (channelId == config.ForwardToChannel)
            {
                config.ForwardToChannel = null;
                enabled = false;
            }
            else
            {
                config.ForwardToChannel = channelId;
                enabled = true;
            }
        });

        return enabled;
    }

    public async Task NotifyOwnersAboutForwardChannelAsync(ulong invokerOwnerId, IUser invokerUser)
    {
        var bs = _bss.Data;
        var optOutIds = bs.ForwardOptOutOwnerIds;

        foreach (var ownerCh in ownerChannels.Values)
        {
            if (ownerCh.Recipient.Id == invokerOwnerId)
                continue;

            if (optOutIds.Contains(ownerCh.Recipient.Id))
                continue;

            try
            {
                await _sender.Response(ownerCh)
                    .Confirm(_strings.GetText(strs.fwch_notify(invokerUser.ToString())))
                    .SendAsync();
            }
            catch
            {
                Log.Warning("Can't notify owner {OwnerId} about channel forward change",
                    ownerCh.Recipient.Id);
            }
        }
    }

    public bool IsForwardToChannelActive()
        => _bss.Data.ForwardToChannel is not null;

    /// <summary>
    /// Adds the specified <paramref name="users"/> to the database. If a database user with placeholder name
    /// and discriminator is present in <paramref name="users"/>, their name and discriminator get updated accordingly.
    /// </summary>
    /// <param name="ctx">This database context.</param>
    /// <param name="users">The users to add or update in the database.</param>
    /// <returns>A tuple with the amount of new users added and old users updated.</returns>
    public async Task<(long UsersAdded, long UsersUpdated)> RefreshUsersAsync(List<IUser> users)
    {
        await using var ctx = _db.GetDbContext();
        var presentDbUsers = await ctx.GetTable<DiscordUser>()
            .Select(x => new
            {
                x.UserId,
                x.Username,
            })
            .Where(x => users.Select(y => y.Id).Contains(x.UserId))
            .ToArrayAsyncEF();

        var usersToAdd = users
            .Where(x => !presentDbUsers.Select(x => x.UserId).Contains(x.Id))
            .Select(x => new DiscordUser()
            {
                UserId = x.Id,
                AvatarId = x.AvatarId,
                Username = x.Username,
            });

        var added = (await ctx.BulkCopyAsync(usersToAdd)).RowsCopied;
        var toUpdateUserIds = presentDbUsers
            .Where(x => x.Username.StartsWith("??"))
            .Select(x => x.UserId)
            .ToArray();

        foreach (var user in users.Where(x => toUpdateUserIds.Contains(x.Id)))
        {
            await ctx.GetTable<DiscordUser>()
                .Where(x => x.UserId == user.Id)
                .UpdateAsync(x => new DiscordUser()
                {
                    Username = user.Username,

                    // .award tends to set AvatarId and DateAdded to NULL, so account for that.
                    AvatarId = user.AvatarId,
                    DateAdded = x.DateAdded ?? DateTime.UtcNow
                });
        }

        return (added, toUpdateUserIds.Length);
    }
}