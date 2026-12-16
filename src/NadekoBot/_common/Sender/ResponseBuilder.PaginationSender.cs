using System.Diagnostics;

namespace NadekoBot.Extensions;

public static class PaginationLifetime
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);

    // The page buttons work until 10 minutes after the last click, and at most 1 hour after the send.
    public static TimeSpan TimeLeft(TimeSpan sinceSent, TimeSpan sinceLastClick)
    {
        var left = IdleTimeout - sinceLastClick;
        var capLeft = MaxLifetime - sinceSent;
        if (capLeft < left)
            left = capLeft;

        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}

public partial class ResponseBuilder
{
    public class PaginationSender<T>
    {
        private const string BUTTON_LEFT = "BUTTON_LEFT";
        private const string BUTTON_RIGHT = "BUTTON_RIGHT";

        // a page update loads items and edits the message, which can take up to 15 s each
        private static readonly TimeSpan _pageLockTimeout = TimeSpan.FromSeconds(30);

        private readonly SourcedPaginatedResponseBuilder<T> _paginationBuilder;
        private readonly ResponseBuilder _builder;
        private readonly DiscordSocketClient _client;
        private int currentPage;

        private NadekoButtonInteractionHandler? left;
        private NadekoButtonInteractionHandler? right;
        private NadekoInteractionBase? extra;

        // one page update at a time, and no update after the buttons expired
        private readonly SemaphoreSlim _pageLock = new(1, 1);
        private long _lastClick;
        private bool _closed;

        public PaginationSender(
            SourcedPaginatedResponseBuilder<T> paginationBuilder,
            ResponseBuilder builder)
        {
            _paginationBuilder = paginationBuilder;
            _builder = builder;

            _client = builder.Client;
            currentPage = paginationBuilder.InitialPage;
        }

        public async Task SendAsync(bool ephemeral = false)
        {
            var lastPage = (_paginationBuilder.Elems - 1)
                           / _paginationBuilder.ItemsPerPage;

            async Task<(string? Text, EmbedBuilder? Embed)> RenderPageAsync(int page)
            {
                var pageItems = (await _paginationBuilder.ItemsFunc(page)).ToArray();
                if (_paginationBuilder.PageTextFunc is { } textFunc)
                    return (textFunc(pageItems, page), null);

                var pageEmbed = await _paginationBuilder.PageFunc(pageItems, page);
                if (_paginationBuilder.AddPaginatedFooter)
                    pageEmbed.AddPaginatedFooter(page, lastPage);

                return (null, pageEmbed);
            }

            var (pageText, embed) = await RenderPageAsync(currentPage);

            NadekoInteractionBase? maybeInter = null;

            var model = await _builder.BuildAsync(ephemeral);

            Task OnArrowClick(SocketMessageComponent smc, int delta)
            {
                Volatile.Write(ref _lastClick, Stopwatch.GetTimestamp());
                _ = UpdatePageAsync(smc, delta);
                return Task.CompletedTask;
            }

            async Task<(NadekoButtonInteractionHandler left, NadekoInteractionBase? extra, NadekoButtonInteractionHandler right)>
                GetInteractions()
            {
                var leftButton = new ButtonBuilder()
                                 .WithStyle(ButtonStyle.Secondary)
                                 .WithCustomId(BUTTON_LEFT)
                                 .WithEmote(InteractionHelpers.ArrowLeft)
                                 .WithDisabled(lastPage == 0 || currentPage <= 0);

                var leftBtnInter = new NadekoButtonInteractionHandler(_client,
                    model.User?.Id ?? 0,
                    leftButton,
                    smc => OnArrowClick(smc, -1),
                    true,
                    singleUse: false,
                    clearAfter: false);

                if (_paginationBuilder.InteractionFunc is not null)
                {
                    maybeInter = await _paginationBuilder.InteractionFunc(currentPage);
                }

                var rightButton = new ButtonBuilder()
                                  .WithStyle(ButtonStyle.Secondary)
                                  .WithCustomId(BUTTON_RIGHT)
                                  .WithEmote(InteractionHelpers.ArrowRight)
                                  .WithDisabled(lastPage == 0 || currentPage >= lastPage);

                var rightBtnInter = new NadekoButtonInteractionHandler(_client,
                    model.User?.Id ?? 0,
                    rightButton,
                    smc => OnArrowClick(smc, 1),
                    true,
                    singleUse: false,
                    clearAfter: false);

                return (leftBtnInter, maybeInter, rightBtnInter);
            }
            
            (left, extra, right) = await GetInteractions();

            async Task UpdatePageAsync(SocketMessageComponent smc, int delta)
            {
                Task? handlers = null;
                try
                {
                    if (!await _pageLock.WaitAsync(_pageLockTimeout))
                        return;

                    try
                    {
                        if (_closed)
                            return;

                        var page = Math.Max(currentPage + delta, 0);
                        if (page > lastPage)
                            return;

                        currentPage = page;

                        var (newText, toSend) = await RenderPageAsync(currentPage);

                        left?.SetCompleted();
                        right?.SetCompleted();
                        extra?.SetCompleted();
                        var (newLeft, newExtra, newRight) = await GetInteractions();
                        (left, extra, right) = (newLeft, newExtra, newRight);

                        var cb = new ComponentBuilder();
                        newLeft.AddTo(cb);
                        newExtra?.AddTo(cb);
                        newRight.AddTo(cb);

                        await smc.ModifyOriginalResponseAsync(x =>
                        {
                            if (toSend is not null)
                            {
                                x.Embed = toSend.Build();
                            }
                            else
                            {
                                x.Content = newText;
                                x.AllowedMentions = model.SanitizeMentions;
                            }

                            x.Components = cb.Build();
                        });

                        handlers = Task.WhenAll(newLeft.RunAsync(smc.Message),
                            newExtra?.RunAsync(smc.Message) ?? Task.CompletedTask,
                            newRight.RunAsync(smc.Message));
                    }
                    finally
                    {
                        _pageLock.Release();
                    }

                    if (handlers is not null)
                        await handlers;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error in pagination: {ErrorMessage}", ex.Message);
                }
            }


            var cb = new ComponentBuilder();
            left.AddTo(cb);
            extra?.AddTo(cb);
            right.AddTo(cb);

            var msg = await model.TargetChannel
                                 .SendMessageAsync(pageText ?? model.Text,
                                     embed: embed?.Build(),
                                     components: cb.Build(),
                                     allowedMentions: model.SanitizeMentions,
                                     messageReference: model.MessageReference);

            _builder.RecordOutputInternal(msg);

            if (lastPage == 0 && _paginationBuilder.InteractionFunc is null)
                return;

            var sent = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastClick, sent);

            var firstHandlers = Task.WhenAll(left.RunAsync(msg),
                extra?.RunAsync(msg) ?? Task.CompletedTask,
                right.RunAsync(msg));

            while (true)
            {
                var now = Stopwatch.GetTimestamp();
                var timeLeft = PaginationLifetime.TimeLeft(Stopwatch.GetElapsedTime(sent, now),
                    Stopwatch.GetElapsedTime(Volatile.Read(ref _lastClick), now));

                if (timeLeft == TimeSpan.Zero)
                    break;

                await Task.Delay(timeLeft);
            }

            // a page update which still runs could put the buttons back after the removal
            var locked = await _pageLock.WaitAsync(_pageLockTimeout);
            try
            {
                _closed = true;
                left?.SetCompleted();
                extra?.SetCompleted();
                right?.SetCompleted();
            }
            finally
            {
                if (locked)
                    _pageLock.Release();
            }

            try
            {
                await firstHandlers;
            }
            catch (Exception ex) when (ex is HttpException or RateLimitedException or TimeoutException)
            {
                // an extra handler which removes the buttons itself failed, the removal below tries again
                Log.Warning(ex, "A page button handler failed: {ErrorMessage}", ex.Message);
            }

            try
            {
                await msg.ModifyAsync(mp => mp.Components = new ComponentBuilder().Build());
            }
            catch (HttpException)
            {
                // the message is gone, so it has no buttons to remove
            }
            catch (Exception ex) when (ex is RateLimitedException or TimeoutException)
            {
                Log.Warning(ex, "Could not remove the page buttons: {ErrorMessage}", ex.Message);
            }
        }
    }
}
