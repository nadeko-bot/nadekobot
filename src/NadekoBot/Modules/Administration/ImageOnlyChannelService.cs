#nullable disable
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NadekoBot.Common.ModuleBehaviors;
using System.Net;
using System.Threading.Channels;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.Administration.Services;

public readonly record struct OnlyChannelSetting(ulong GuildId, OnlyChannelType Type, OnlyChannelPunishment Punishment);

public sealed class SomethingOnlyChannelService : IExecOnMessage, IExecNoCommand
{
    public int Priority { get; } = 0;
    private readonly IMemoryCache _ticketCache;
    private readonly DiscordSocketClient _client;
    private readonly DbService _db;
    private readonly IntentState _intents;

    // channel ids are unique across servers, so one map keyed by channel serves every server
    private readonly ConcurrentDictionary<ulong, OnlyChannelSetting> _channels;

    private const int DELETE_QUEUE_SIZE = 1000;
    private const int MAX_PENDING_PER_CHANNEL = 200;
    private const int BULK_DELETE_MAX = 100;
    private static readonly TimeSpan _batchWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _callGap = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _callTimeout = TimeSpan.FromSeconds(30);

    private static readonly QueueDropWarning _deleteDropWarning = new("only-channel delete");
    private static readonly QueueDropWarning _channelDropWarning = new("only-channel delete (one channel)");

    private readonly TimeProvider _time;
    private readonly Channel<IUserMessage> _deleteQueue;

    // pending deletes for each channel, so a flood in one channel cannot push out the deletes of other servers
    private readonly ConcurrentDictionary<ulong, int> _pending = new();

    public SomethingOnlyChannelService(
        IMemoryCache ticketCache,
        DiscordSocketClient client,
        DbService db,
        IntentState intents,
        TimeProvider timeProvider = null)
    {
        _ticketCache = ticketCache;
        _client = client;
        _db = db;
        _intents = intents;
        _time = timeProvider ?? TimeProvider.System;

        _deleteQueue = Channel.CreateBounded<IUserMessage>(
            new BoundedChannelOptions(DELETE_QUEUE_SIZE)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            },
            dropped =>
            {
                ReleasePending(dropped.Channel.Id);
                _deleteDropWarning.Dropped();
            });

        using var uow = _db.GetDbContext();
        var rows = uow.Set<ImageOnlyChannel>()
            .Select(x => new { x.ChannelId, x.GuildId, x.Type, x.Punishment })
            .ToList();

        _channels = new();
        foreach (var row in rows)
            _channels[row.ChannelId] = new(row.GuildId, row.Type, row.Punishment);

        _ = Task.Run(DeleteQueueRunner);

        _client.ChannelDestroyed += ClientOnChannelDestroyed;
    }

    private Task ClientOnChannelDestroyed(SocketChannel ch)
    {
        if (ch is not IGuildChannel gch || GetMode(gch.GuildId, gch.Id) is null)
            return Task.CompletedTask;

        var guildId = gch.GuildId;
        var channelId = gch.Id;
        _ = Task.Run(() => DisableDeletedChannelInternalAsync(guildId, channelId));
        return Task.CompletedTask;
    }

    private async Task DisableDeletedChannelInternalAsync(ulong guildId, ulong channelId)
    {
        try
        {
            await DisableAsync(guildId, channelId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to turn off the deleted only-channel {ChannelId}", channelId);
        }
    }

    private async Task DeleteQueueRunner()
    {
        while (true)
        {
            try
            {
                await _deleteQueue.Reader.WaitToReadAsync();

                // the wait collects more messages, so one bulk delete removes many
                await Task.Delay(_batchWait, _time);

                var byChannel = new Dictionary<ulong, (ITextChannel Channel, HashSet<ulong> Ids)>();
                var taken = 0;
                while (taken < DELETE_QUEUE_SIZE && _deleteQueue.Reader.TryRead(out var msg))
                {
                    taken++;
                    ReleasePending(msg.Channel.Id);
                    if (msg.Channel is not ITextChannel tch)
                        continue;

                    if (!byChannel.TryGetValue(tch.Id, out var entry))
                        byChannel[tch.Id] = entry = (tch, new());

                    entry.Ids.Add(msg.Id);
                }

                var first = true;
                foreach (var (tch, ids) in byChannel.Values)
                {
                    foreach (var chunk in ids.Chunk(BULK_DELETE_MAX))
                    {
                        // an admin or a 403 can turn the channel off while its messages wait
                        if (GetSetting(tch.GuildId, tch.Id) is null)
                            break;

                        if (!first)
                            await Task.Delay(_callGap, _time);

                        first = false;
                        await DeleteChunkAsync(tch, chunk);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error in the delete loop of only-channels");
            }
        }
    }

    private async Task DeleteChunkAsync(ITextChannel tch, ulong[] ids)
    {
        using var cts = new CancellationTokenSource(_callTimeout, _time);
        var opts = new RequestOptions
        {
            CancelToken = cts.Token
        };

        try
        {
            // the messages are seconds old, far below the 14 day limit of a bulk delete
            if (ids.Length == 1)
                await tch.DeleteMessageAsync(ids[0], opts);
            else
                await tch.DeleteMessagesAsync(ids, opts);
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden
                                       || ex.DiscordCode == DiscordErrorCode.UnknownChannel)
        {
            try
            {
                await DisableOnceAsync(tch.GuildId, tch.Id);
            }
            catch (Exception disableEx)
            {
                Log.Warning(disableEx, "Unable to turn off the only-channel {ChannelId}", tch.Id);
            }
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            // someone else already deleted the message
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            Log.Warning("Deleting {Count} messages in only-channel {ChannelId} took too long", ids.Length, tch.Id);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error deleting {Count} messages in only-channel {ChannelId}", ids.Length, tch.Id);
        }
    }

    public OnlyChannelSetting? GetSetting(ulong guildId, ulong channelId)
        => _channels.TryGetValue(channelId, out var setting) && setting.GuildId == guildId
            ? setting
            : null;

    public OnlyChannelType? GetMode(ulong guildId, ulong channelId)
        => GetSetting(guildId, channelId)?.Type;

    // Without a punishment, the same type turns the channel off. Returns true when the channel now has the type.
    public async Task<bool> ToggleAsync(
        ulong guildId,
        ulong channelId,
        OnlyChannelType type,
        OnlyChannelPunishment? punishment = null)
    {
        var current = GetSetting(guildId, channelId);
        if (punishment is null && current?.Type == type)
        {
            await DisableAsync(guildId, channelId);
            return false;
        }

        // a lock would also stop the member from typing commands
        var newPunishment = type == OnlyChannelType.Command
            ? OnlyChannelPunishment.Delete
            : punishment ?? current?.Punishment ?? OnlyChannelPunishment.Lock;

        await using (var uow = _db.GetDbContext())
        {
            await using var tx = await uow.Database.BeginTransactionAsync();

            await uow.GetTable<ImageOnlyChannel>()
                .Where(x => x.ChannelId == channelId)
                .DeleteAsync();

            await uow.GetTable<ImageOnlyChannel>()
                .InsertAsync(() => new()
                {
                    GuildId = guildId,
                    ChannelId = channelId,
                    Type = type,
                    Punishment = newPunishment,
                    DateAdded = DateTime.UtcNow
                });

            await tx.CommitAsync();
        }

        _channels[channelId] = new(guildId, type, newPunishment);
        return true;
    }

    public async Task DisableAsync(ulong guildId, ulong channelId)
    {
        await using (var uow = _db.GetDbContext())
        {
            await uow.GetTable<ImageOnlyChannel>()
                .Where(x => x.GuildId == guildId && x.ChannelId == channelId)
                .DeleteAsync();
        }

        if (_channels.TryGetValue(channelId, out var setting) && setting.GuildId == guildId)
            _channels.TryRemove(channelId, out _);
    }

    // many messages can find a missing permission at the same time, so only the first one writes
    private async Task DisableOnceAsync(ulong guildId, ulong channelId)
    {
        if (GetSetting(guildId, channelId) is null || !_channels.TryRemove(channelId, out _))
            return;

        await using var uow = _db.GetDbContext();
        await uow.GetTable<ImageOnlyChannel>()
            .Where(x => x.GuildId == guildId && x.ChannelId == channelId)
            .DeleteAsync();
    }

    private bool TryGetChannel(IUserMessage msg, out ITextChannel tch, out OnlyChannelSetting setting)
    {
        setting = default;
        tch = msg.Channel as ITextChannel;

        // Without Message Content the bot cannot see a link or a command, and would delete every message.
        return _intents.MessageContent
               && tch is not null
               && _channels.TryGetValue(tch.Id, out setting)
               && setting.GuildId == tch.GuildId;
    }

#nullable enable
    public async ValueTask<bool> ExecOnMessageAsync(IGuild? guild, IUserMessage msg)
#nullable disable
    {
        // a command-only channel waits until the bot knows that the message ran no command
        if (!TryGetChannel(msg, out var tch, out var setting) || setting.Type == OnlyChannelType.Command)
            return false;

        if (!await ShouldDeleteAsync(tch, msg, setting))
            return false;

        if (IsLock(tch, setting) && AddUserTicket(tch.GuildId, msg.Author.Id))
        {
            try
            {
                await tch.AddPermissionOverwriteAsync(msg.Author, new(sendMessages: PermValue.Deny));
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                await DisableOnceAsync(tch.GuildId, tch.Id);
                return false;
            }

            Log.Warning("{Type}-Only Channel: User {User} [{UserId}] has been banned from typing in the channel [{ChannelId}]",
                setting.Type,
                msg.Author,
                msg.Author.Id,
                msg.Channel.Id);
        }

        QueueDelete(msg);
        return true;
    }

#nullable enable
    public async ValueTask ExecOnNoCommandAsync(IGuild? guild, IUserMessage msg)
#nullable disable
    {
        if (guild is null
            || !TryGetChannel(msg, out var tch, out var setting)
            || setting.Type != OnlyChannelType.Command)
            return;

        if (await ShouldDeleteAsync(tch, msg, setting))
            QueueDelete(msg);
    }

    private void QueueDelete(IUserMessage msg)
    {
        var channelId = msg.Channel.Id;
        if (_pending.AddOrUpdate(channelId, 1, static (_, n) => n + 1) > MAX_PENDING_PER_CHANNEL)
        {
            ReleasePending(channelId);
            _channelDropWarning.Dropped();
            return;
        }

        _deleteQueue.Writer.TryWrite(msg);
    }

    // only only-channels add an entry, so the map stays small
    private void ReleasePending(ulong channelId)
        => _pending.AddOrUpdate(channelId, 0, static (_, n) => Math.Max(0, n - 1));

    // True when the message breaks the rule of the channel and the bot can delete it.
    // A command-only channel calls this only for a message which ran no command.
    public async ValueTask<bool> ShouldDeleteAsync(ITextChannel tch, IUserMessage msg, OnlyChannelSetting setting)
    {
        // an alias, the AI agent or a scheduled command runs as the member, but the member did not type it
        if (msg is DoAsUserMessage || msg.Author.IsBot || msg.Author.IsWebhook)
            return false;

        if (setting.Type == OnlyChannelType.Image && msg.Attachments.Any(x => x is { Height: > 0, Width: > 0 }))
            return false;

        if (setting.Type == OnlyChannelType.Link && msg.Content.TryGetUrlPath(out _))
            return false;

        // the gateway sends the member with each message, so no REST call is needed
        var user = msg.Author as IGuildUser
                   ?? await tch.Guild.GetUserAsync(msg.Author.Id, CacheMode.CacheOnly);

        if (user is null)
            return false;

        if (user.Id == tch.Guild.OwnerId || user.GuildPermissions.Administrator)
            return false;

        // ignore users higher in hierarchy
        var botUser = await tch.Guild.GetCurrentUserAsync();
        if (user.GetRoles().Max(x => x.Position) >= botUser.GetRoles().Max(x => x.Position))
            return false;

        var botPerms = botUser.GetPermissions(tch);
        var isLock = IsLock(tch, setting);

        // manage roles is the channel's Manage Permissions, needed for the overwrite which stops the user
        if (!botPerms.ManageMessages || (isLock && (!botPerms.ManageChannel || !botPerms.ManageRoles)))
        {
            await DisableOnceAsync(tch.GuildId, tch.Id);
            return false;
        }

        return true;
    }

    // old settings can have a lock on a thread, which has no member overwrites
    private static bool IsLock(ITextChannel tch, OnlyChannelSetting setting)
        => setting.Punishment == OnlyChannelPunishment.Lock && tch is not IThreadChannel;

    private bool AddUserTicket(ulong guildId, ulong userId)
    {
        var old = _ticketCache.GetOrCreate($"{guildId}_{userId}",
            entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1);
                return 0;
            });

        _ticketCache.Set($"{guildId}_{userId}", ++old);

        // if this is the third time that the user posts a
        // non image in an image-only channel on this server 
        return old > 2;
    }
}
