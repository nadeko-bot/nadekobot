using System.Diagnostics;
using System.Net;
using System.Threading.Channels;

namespace NadekoBot.Extensions;

/// <summary>Keeps the arrows of the lists in one channel below the limit of Fluxer, which other reactions need too.</summary>
public static class PageArrowLimit
{
    public const int MAX_REACTIONS = 16;
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private const int MAX_CHANNELS = 1_000;

    private static readonly Lock _lock = new();
    private static readonly Dictionary<ulong, (long Start, int Count)> _used = [];

    public static bool TryTake(ulong channelId, int count, TimeProvider time)
    {
        var now = time.GetTimestamp();
        lock (_lock)
        {
            if (_used.Count >= MAX_CHANNELS)
            {
                foreach (var (id, old) in _used)
                {
                    if (time.GetElapsedTime(old.Start, now) >= Window)
                        _used.Remove(id);
                }
            }

            if (!_used.TryGetValue(channelId, out var used) || time.GetElapsedTime(used.Start, now) >= Window)
                used = (now, 0);

            if (used.Count + count > MAX_REACTIONS)
                return false;

            _used[channelId] = used with { Count = used.Count + count };
            return true;
        }
    }
}

public partial class ResponseBuilder
{
    public partial class PaginationSender<T>
    {
        private const string ARROW_LEFT = "⬅";
        private const string ARROW_RIGHT = "➡";
        private const int MAX_WAITING_CLICKS = 8;

        private static readonly Emoji[] _arrows = [new(ARROW_LEFT + "\uFE0F"), new(ARROW_RIGHT + "\uFE0F")];

        // Fluxer has no buttons. The bot cannot remove the reaction of a member in each channel,
        // so a member turns a page when they add the arrow and also when they take it away.
        private async Task SendWithReactionsAsync(ResponseMessageModel model, Embed firstPage, int? lastPage)
        {
            var msg = await model.TargetChannel
                                 .SendMessageAsync(model.Text,
                                     embed: firstPage,
                                     allowedMentions: model.SanitizeMentions,
                                     messageReference: model.MessageReference);

            _builder.RecordOutputInternal(msg);

            if (lastPage == 0
                || model.User is not { } user
                || !PageArrowLimit.TryTake(msg.Channel.Id, _arrows.Length, TimeProvider.System))
                return;

            var clicks = System.Threading.Channels.Channel.CreateBounded<int>(new BoundedChannelOptions(MAX_WAITING_CLICKS)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true
            });

            Task OnReaction(Cacheable<IUserMessage, ulong> _, Cacheable<IMessageChannel, ulong> __, SocketReaction reaction)
            {
                if (reaction.MessageId == msg.Id && reaction.UserId == user.Id)
                {
                    var delta = reaction.Emote.Name.WithoutEmojiStyle() switch
                    {
                        ARROW_LEFT => -1,
                        ARROW_RIGHT => 1,
                        _ => 0
                    };
                    if (delta != 0)
                        clicks.Writer.TryWrite(delta);
                }

                return Task.CompletedTask;
            }

            _client.ReactionAdded += OnReaction;
            _client.ReactionRemoved += OnReaction;
            try
            {
                foreach (var arrow in _arrows)
                    await msg.AddReactionAsync(arrow);

                await TurnPagesAsync(msg, clicks.Reader, lastPage);

                foreach (var arrow in _arrows)
                    await msg.RemoveReactionAsync(arrow, _client.CurrentUser);
            }
            catch (HttpException ex)
            {
                // The bot has no permission for reactions there, the channel is too busy, or the message is gone.
                Log.Debug("The page arrows stopped in channel {ChannelId}: {Status}", msg.Channel.Id, (int)ex.HttpCode);
            }
            finally
            {
                _client.ReactionAdded -= OnReaction;
                _client.ReactionRemoved -= OnReaction;
            }
        }

        private async Task<Embed> BuildPageAsync(int? lastPage)
        {
            var items = (await _paginationBuilder.ItemsFunc(currentPage)).ToArray();
            var embed = await _paginationBuilder.PageFunc(items, currentPage);
            if (_paginationBuilder.AddPaginatedFooter)
                embed.AddPaginatedFooter(currentPage, lastPage);

            return embed.Build();
        }

        private async Task TurnPagesAsync(IUserMessage msg, ChannelReader<int> clicks, int? lastPage)
        {
            var sent = Stopwatch.GetTimestamp();
            var lastClick = sent;
            while (true)
            {
                var timeLeft = PaginationLifetime.TimeLeft(Stopwatch.GetElapsedTime(sent), Stopwatch.GetElapsedTime(lastClick));
                if (timeLeft == TimeSpan.Zero)
                    return;

                int delta;
                using (var timeout = new CancellationTokenSource(timeLeft))
                {
                    try
                    {
                        delta = await clicks.ReadAsync(timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                lastClick = Stopwatch.GetTimestamp();
                while (clicks.TryRead(out var more))
                    delta += more;

                var page = Math.Clamp(currentPage + delta, 0, lastPage ?? int.MaxValue);
                if (page == currentPage)
                    continue;

                currentPage = page;
                try
                {
                    var embed = await BuildPageAsync(lastPage);
                    await msg.ModifyAsync(x => x.Embed = embed);
                }
                catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error in pagination: {ErrorMessage}", ex.Message);
                }
            }
        }
    }
}
