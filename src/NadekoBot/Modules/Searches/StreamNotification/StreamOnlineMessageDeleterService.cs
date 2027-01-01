#nullable disable
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Searches.Common;

namespace NadekoBot.Modules.Searches.Services;

public sealed class StreamOnlineMessageDeleterService : INService, IReadyExecutor
{
    private readonly StreamNotificationService _notifService;
    private readonly DbService _db;
    private readonly DiscordSocketClient _client;
    private readonly IPubSub _pubSub;
    private readonly ShardData _shardData;

    public StreamOnlineMessageDeleterService(
        StreamNotificationService notifService,
        DbService db,
        IPubSub pubSub,
        DiscordSocketClient client,
        ShardData shardData)
    {
        _shardData = shardData;
        _notifService = notifService;
        _db = db;
        _client = client;
        _pubSub = pubSub;
    }

    public async Task OnReadyAsync()
    {
        _notifService.OnlineMessagesSent += OnOnlineMessagesSent;

        // Each platform deletes its own messages.
        if (_client.ShardId == 0 || _shardData.IsFluxer)
            await _pubSub.Sub(_notifService.StreamsOfflineKey, OnStreamsOffline);
    }

    private async Task OnOnlineMessagesSent(
        FollowedStream.FType type,
        string name,
        IReadOnlyCollection<(ulong, ulong)> pairs)
    {
        await using var ctx = _db.GetDbContext();
        foreach (var (channelId, messageId) in pairs)
        {
            await ctx.GetTable<StreamOnlineMessage>()
                     .InsertAsync(() => new()
                     {
                         Name = name,
                         Type = type,
                         MessageId = messageId,
                         ChannelId = channelId,
                         DateAdded = DateTime.UtcNow,
                     });
        }
    }

    private async ValueTask OnStreamsOffline(List<StreamData> streamDatas)
    {
        if (_client.ShardId != 0 && !_shardData.IsFluxer)
            return;

        var pairs = await GetMessagesToDelete(streamDatas);

        foreach (var (channelId, messageId) in pairs)
        {
            try
            {
                var textChannel = await _client.GetChannelAsync(channelId) as ITextChannel;
                if (textChannel is null)
                    continue;

                await textChannel.DeleteMessageAsync(messageId);
            }
            catch
            {
                continue;
            }
        }
    }

    private async Task<IEnumerable<(ulong, ulong)>> GetMessagesToDelete(List<StreamData> streamDatas)
    {
        await using var ctx = _db.GetDbContext();

        var toReturn = new List<(ulong, ulong)>();
        foreach (var sd in streamDatas)
        {
            var key = sd.CreateKey();
            // older rows hold the name in lower case
            var name = key.Name.ToLowerInvariant();
            var toDelete = await ctx.GetTable<StreamOnlineMessage>()
                                    .Where(Queries.OnPlatform<StreamOnlineMessage>(x => x.ChannelId, _shardData.IsFluxer))
                                    .Where(x => (x.Type == key.Type && x.Name.ToLower() == name)
                                                || Sql.DateDiff(Sql.DateParts.Day, x.DateAdded, DateTime.UtcNow) > 1)
                                    .DeleteWithOutputAsync();

            toReturn.AddRange(toDelete.Select(x => (x.ChannelId, x.MessageId)));
        }

        return toReturn;
    }
}