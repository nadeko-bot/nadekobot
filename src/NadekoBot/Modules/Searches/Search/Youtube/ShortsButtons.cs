using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Modules.Permissions.Services;
using NadekoBot.Modules.Utility.AiAgent;

namespace NadekoBot.Modules.Searches;

public enum ShortsAction
{
    // Next on a public message, which opens a private message.
    Open,
    Next,
    Reveal
}

// The button id holds the search and the place in it, so one handler on each shard answers each click, also after a restart.
public sealed class ShortsButtons(
    DiscordSocketClient client,
    YoutubeShortsService shorts,
    IBotStrings strings,
    IBotCache cache,
    BlacklistService blacklist) : INService, IReadyExecutor
{
    public const string ID_PREFIX = "n:shorts:";

    private const int QUEUE_SIZE = 256;
    private const int WORKERS = 4;
    private const long DROP_LOG_INTERVAL_MS = 60_000;

    // Discord takes an answer to a click only for 3 s.
    private static readonly TimeSpan _maxWait = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan _memberRevealInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _serverRevealInterval = TimeSpan.FromSeconds(2);

    private static readonly MessageComponent _noComponents = new ComponentBuilder().Build();

    // A click is worth nothing after 3 s, so a full rate-limit bucket fails the call instead of waiting.
    private static readonly RequestOptions _clickOptions = new() { RetryMode = RetryMode.Retry502 };

    private readonly Channel<QueuedClick> _clicks = Channel.CreateBounded<QueuedClick>(new BoundedChannelOptions(QUEUE_SIZE)
    {
        SingleReader = false,
        SingleWriter = false
    });

    private readonly ConcurrentDictionary<ulong, bool> _waiting = new();
    private int _started;
    private long _dropped;
    private long _lastDropLog;

    public Task OnReadyAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return Task.CompletedTask;

        client.InteractionCreated += OnInteractionInternal;
        for (var i = 0; i < WORKERS; i++)
            _ = Task.Run(ClickLoopInternalAsync);

        return Task.CompletedTask;
    }

    public static string CreateId(ShortsAction action, string sessionId, int index)
    {
        var op = action switch
        {
            ShortsAction.Open => 'o',
            ShortsAction.Next => 'n',
            _ => 'r'
        };

        return $"{ID_PREFIX}{op}:{sessionId}:{index.ToString(CultureInfo.InvariantCulture)}";
    }

    public static bool TryParseId(string customId, out ShortsAction action, out string sessionId, out int index)
    {
        action = default;
        sessionId = string.Empty;
        index = 0;
        if (!customId.StartsWith(ID_PREFIX, StringComparison.Ordinal))
            return false;

        var parts = customId[ID_PREFIX.Length..].Split(':');
        if (parts.Length != 3
            || !YoutubeShortsService.IsSessionId(parts[1])
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out index)
            || index >= YoutubeShortsService.MAX_SHORTS)
            return false;

        switch (parts[0])
        {
            case "o":
                action = ShortsAction.Open;
                break;
            case "n":
                action = ShortsAction.Next;
                break;
            case "r":
                action = ShortsAction.Reveal;
                break;
            default:
                return false;
        }

        sessionId = parts[1];
        return true;
    }

    // The answer of the command and each shared Short get this button, so each member can scroll on from there.
    public static MessageComponent CreatePublic(string nextLabel, string sessionId, int nextIndex)
        => new ComponentBuilder()
           .WithButton(nextLabel, CreateId(ShortsAction.Open, sessionId, nextIndex), ButtonStyle.Primary)
           .Build();

    private MessageComponent CreatePrivate(ulong? guildId, string sessionId, int index, int count, bool revealed)
    {
        var cb = new ComponentBuilder();

        // A direct message has nobody to share with.
        if (guildId is not null)
            cb.WithButton(strings.GetText(revealed ? strs.shorts_revealed : strs.shorts_reveal, guildId),
                CreateId(ShortsAction.Reveal, sessionId, index),
                ButtonStyle.Success,
                disabled: revealed);

        cb.WithButton(strings.GetText(strs.shorts_next, guildId),
            CreateId(ShortsAction.Next, sessionId, index + 1),
            ButtonStyle.Primary,
            disabled: index + 1 >= count);

        return cb.Build();
    }

    // Gateway handler: no I/O and no task for each click.
    private Task OnInteractionInternal(SocketInteraction interaction)
    {
        if (interaction is not SocketMessageComponent smc
            || !smc.Data.CustomId.StartsWith(ID_PREFIX, StringComparison.Ordinal))
            return Task.CompletedTask;

        var userId = smc.User.Id;
        if (blacklist.IsBlacklisted(smc.GuildId, smc.ChannelId, userId)
            || !_waiting.TryAdd(userId, true))
            return Task.CompletedTask;

        if (_clicks.Writer.TryWrite(new(smc, Stopwatch.GetTimestamp())))
            return Task.CompletedTask;

        _waiting.TryRemove(userId, out _);
        LogDropInternal();
        return Task.CompletedTask;
    }

    private void LogDropInternal()
    {
        Interlocked.Increment(ref _dropped);

        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastDropLog);
        if (now - last < DROP_LOG_INTERVAL_MS
            || Interlocked.CompareExchange(ref _lastDropLog, now, last) != last)
            return;

        Log.Warning("The Shorts click queue is full, so the bot dropped {Count} clicks", Interlocked.Exchange(ref _dropped, 0));
    }

    private async Task ClickLoopInternalAsync()
    {
        await foreach (var click in _clicks.Reader.ReadAllAsync())
        {
            var userId = click.Interaction.User.Id;
            try
            {
                await AnswerInternalAsync(click);
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownInteraction)
            {
                Log.Debug("The Shorts click of {UserId} expired before the bot answered", userId);
            }
            catch (Exception ex) when (ex is RateLimitedException or TimeoutException)
            {
                Log.Debug(ex, "The bot could not answer the Shorts click of {UserId} in time", userId);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not answer the Shorts click of {UserId}", userId);
            }
            finally
            {
                _waiting.TryRemove(userId, out _);
            }
        }
    }

    private async Task AnswerInternalAsync(QueuedClick click)
    {
        if (Stopwatch.GetElapsedTime(click.QueuedAt) > _maxWait)
            return;

        var smc = click.Interaction;
        if (!TryParseId(smc.Data.CustomId, out var action, out var sessionId, out var index))
            return;

        var list = await shorts.GetSessionAsync(sessionId);
        if (list is null || index >= list.Length)
        {
            await AnswerExpiredInternalAsync(smc, action);
            return;
        }

        var page = YoutubeShortsService.FormatPage(list[index], index, list.Length);
        switch (action)
        {
            case ShortsAction.Open:
                await smc.RespondAsync(page,
                    components: CreatePrivate(smc.GuildId, sessionId, index, list.Length, false),
                    ephemeral: true,
                    allowedMentions: AllowedMentions.None,
                    options: _clickOptions);
                break;
            case ShortsAction.Next:
                await smc.UpdateAsync(p =>
                    {
                        p.Content = page;
                        p.Components = CreatePrivate(smc.GuildId, sessionId, index, list.Length, false);
                        p.AllowedMentions = AllowedMentions.None;
                    },
                    _clickOptions);
                break;
            default:
                await RevealInternalAsync(smc, list, sessionId, index);
                break;
        }
    }

    private async Task AnswerExpiredInternalAsync(SocketMessageComponent smc, ShortsAction action)
    {
        var text = strings.GetText(strs.shorts_expired, smc.GuildId);
        if (action == ShortsAction.Open)
        {
            // The public button goes away, so the next member does not click it in vain.
            try
            {
                await smc.UpdateAsync(static p => p.Components = _noComponents, _clickOptions);
            }
            catch (HttpException ex) when (ex.DiscordCode != DiscordErrorCode.UnknownInteraction)
            {
                // The failed update answered nothing, so the member still gets the private answer.
                Log.Debug("Could not remove an expired Shorts button in channel {ChannelId}: {Error}", smc.ChannelId, ex.Message);
                await smc.RespondAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None, options: _clickOptions);
                return;
            }

            await smc.FollowupAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None, options: _clickOptions);
            return;
        }

        await smc.UpdateAsync(p =>
            {
                p.Content = text;
                p.Components = _noComponents;
            },
            _clickOptions);
    }

    private async Task RevealInternalAsync(SocketMessageComponent smc, YoutubeShort[] list, string sessionId, int index)
    {
        // The interaction can post where the member cannot, so the member's own permission decides.
        if (smc.GuildId is not { } guildId
            || smc.User is not IGuildUser member
            || (smc.Channel as ITextChannel ?? client.GetChannel(smc.ChannelId ?? 0) as ITextChannel) is not { } channel
            || !AgentPermissions.CanSend(member, channel))
        {
            await RespondPrivateInternalAsync(smc, strs.shorts_reveal_no_perm);
            return;
        }

        // The bot posts only where it may send, and an archived thread takes no message from it.
        if (client.GetGuild(guildId)?.CurrentUser is not { } bot
            || channel is IThreadChannel { IsArchived: true }
            || !AgentPermissions.CanSend(bot, channel))
        {
            await RespondPrivateInternalAsync(smc, strs.shorts_reveal_failed);
            return;
        }

        var memberKey = new TypedKey<bool>($"search:shorts:reveal:u:{member.Id}");
        if (!await cache.AddAsync(memberKey, true, _memberRevealInterval, overwrite: false))
        {
            await RespondPrivateInternalAsync(smc, strs.shorts_reveal_cooldown);
            return;
        }

        var serverKey = new TypedKey<bool>($"search:shorts:reveal:g:{guildId}");
        if (!await cache.AddAsync(serverKey, true, _serverRevealInterval, overwrite: false))
        {
            await cache.RemoveAsync(memberKey);
            await RespondPrivateInternalAsync(smc, strs.shorts_reveal_busy);
            return;
        }

        var item = list[index];
        var shared = strings.GetText(strs.shorts_shared(member.Mention), guildId);
        var text = item.Title.Length == 0
            ? $"{shared}\n{item.Url}"
            : $"{shared}\n{item.Title}\n{item.Url}";

        var next = index + 1 < list.Length
            ? CreatePublic(strings.GetText(strs.shorts_next, guildId), sessionId, index + 1)
            : null;

        // The share goes out before the button changes, so a failed share leaves Reveal on.
        var deferred = false;
        try
        {
            await smc.DeferAsync(options: _clickOptions);
            deferred = true;
            await smc.FollowupAsync(text,
                ephemeral: false,
                allowedMentions: AllowedMentions.None,
                components: next,
                options: _clickOptions);
        }
        catch (Exception ex)
        {
            // Nothing went out, so the member and the server can share again at once.
            await RemoveKeyInternalAsync(memberKey);
            await RemoveKeyInternalAsync(serverKey);
            if (!deferred)
                throw;

            Log.Warning(ex, "Could not share a Short in channel {ChannelId}", channel.Id);
            await smc.FollowupAsync(strings.GetText(strs.shorts_reveal_failed, guildId),
                ephemeral: true,
                allowedMentions: AllowedMentions.None,
                options: _clickOptions);
            return;
        }

        try
        {
            await smc.ModifyOriginalResponseAsync(p => p.Components = CreatePrivate(guildId, sessionId, index, list.Length, true),
                _clickOptions);
        }
        catch (Exception ex)
        {
            // The share went out, so only the Reveal button stays on.
            Log.Warning(ex, "Could not turn off the Reveal button in channel {ChannelId}", channel.Id);
        }
    }

    // A failed cleanup must not hide the error of the share.
    private async Task RemoveKeyInternalAsync(TypedKey<bool> key)
    {
        try
        {
            await cache.RemoveAsync(key);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not remove a Shorts cooldown key");
        }
    }

    private Task RespondPrivateInternalAsync(SocketMessageComponent smc, LocStr text)
        => smc.RespondAsync(strings.GetText(text, smc.GuildId),
            ephemeral: true,
            allowedMentions: AllowedMentions.None,
            options: _clickOptions);

    private readonly record struct QueuedClick(SocketMessageComponent Interaction, long QueuedAt);
}
