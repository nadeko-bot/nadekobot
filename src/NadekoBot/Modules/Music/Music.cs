#nullable disable
using NadekoBot.Modules.Music.Services;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Patronage;

namespace NadekoBot.Modules.Music;

[PatronOnly(PatronTier.X)]
public sealed partial class Music : NadekoModule<IMusicService>
{
    public enum All
    {
        All = -1
    }

    public enum InputRepeatType
    {
        N = 0,
        No = 0,
        None = 0,
        T = 1,
        Track = 1,
        S = 1,
        Song = 1,
        Q = 2,
        Queue = 2,
        Playlist = 2,
        Pl = 2
    }

    public const string MUSIC_ICON_URL = "https://i.imgur.com/nhKS3PT.png";

    private const int LQ_ITEMS_PER_PAGE = 9;

    private readonly ILogCommandService _logService;
    private readonly ILyricsService _lyricsService;
    private readonly BotPolicy _policy;
    private readonly IBotCreds _creds;

    public Music(ILogCommandService logService, ILyricsService lyricsService, BotPolicy policy, IBotCreds creds)
    {
        _policy = policy;
        _creds = creds;
        _logService = logService;
        _lyricsService = lyricsService;
    }

    private async Task<bool> ValidateAsync()
    {
        var user = (IGuildUser)ctx.User;
        var userVoiceChannelId = user.VoiceChannel?.Id;

        if (userVoiceChannelId is null)
        {
            await Response().Error(strs.must_be_in_voice).SendAsync();
            return false;
        }

        var currentUser = await ctx.Guild.GetCurrentUserAsync();
        if (currentUser.VoiceChannel?.Id != userVoiceChannelId)
        {
            await Response().Error(strs.not_with_bot_in_voice).SendAsync();
            return false;
        }

        return true;
    }

    private async Task<bool> QueuePreconditionInternalAsync()
    {
        var user = (IGuildUser)ctx.User;
        var voiceChannelId = user.VoiceChannel?.Id;

        if (voiceChannelId is null)
        {
            await Response().Error(strs.must_be_in_voice).SendAsync();
            return false;
        }

        _ = ctx.Channel.TriggerTypingAsync();

        var botUser = await ctx.Guild.GetCurrentUserAsync();
        await _service.EnsureVoiceChannelAsync(ctx.Guild.Id, voiceChannelId!.Value);

        if (botUser.VoiceChannel?.Id != voiceChannelId)
        {
            await Response().Error(strs.not_with_bot_in_voice).SendAsync();
            return false;
        }

        return true;
    }

    private async Task QueueByQuery(string query, bool asNext = false, MusicPlatform? forcePlatform = null)
    {
        var user = (IGuildUser)ctx.User;
        var voiceChannelId = user.VoiceChannel?.Id;

        if (voiceChannelId is null)
        {
            await Response().Error(strs.must_be_in_voice).SendAsync();
            return;
        }

        _ = ctx.Channel.TriggerTypingAsync();

        var botUser = await ctx.Guild.GetCurrentUserAsync();

        // A new song can start an idle player, so a member of another channel must not add one.
        if (botUser.VoiceChannel is { } botChannel
            && botChannel.Id != voiceChannelId
            && _service.TryGetMusicPlayer(ctx.Guild.Id, out var current)
            && (current.IsStopped || current.GetCurrentTrack(out _) is null))
        {
            await Response().Error(strs.not_with_bot_in_voice).SendAsync();
            return;
        }

        // create the player early (doesn't need voice proxy yet)
        var mp = await _service.GetOrCreateMusicPlayerAsync((ITextChannel)ctx.Channel);
        if (mp.IsQueueFull)
        {
            await Response().Error(strs.queue_full(mp.MaxQueueSize)).SendAsync();
            return;
        }

        // run voice join and track resolution in parallel
        var voiceTask = _service.EnsureVoiceChannelAsync(ctx.Guild.Id, voiceChannelId.Value);
        var resolveTask = mp.TryEnqueueTrackAsync(
            query,
            ctx.User.ToString(),
            asNext,
            _policy.CanReachLocalNetwork(_creds, ctx.Message),
            forcePlatform);

        await Task.WhenAll(voiceTask, resolveTask);

        // attach voice proxy to player now that voice is connected
        _service.AttachProxy(ctx.Guild.Id);

        if (botUser.VoiceChannel?.Id != voiceChannelId)
        {
            await Response().Error(strs.not_with_bot_in_voice).SendAsync();
            return;
        }

        var (trackInfo, index) = resolveTask.Result;
        if (trackInfo is null)
        {
            await Response().Error(strs.track_not_found).SendAsync();
            return;
        }

        try
        {
            var embed = CreateEmbed()
                .WithOkColor()
                .WithAuthor(GetText(strs.queued_track) + " #" + (index + 1), MUSIC_ICON_URL)
                .WithDescription($"{trackInfo.PrettyName()}\n{GetText(strs.queue)} ")
                .WithFooter(trackInfo.Platform.ToString());

            if (!string.IsNullOrWhiteSpace(trackInfo.Thumbnail))
                embed.WithThumbnailUrl(trackInfo.Thumbnail);

            var queuedMessage = await _service.SendToOutputAsync(ctx.Guild.Id, embed);
            queuedMessage?.DeleteAfter(10, _logService);
            if (mp.IsStopped)
            {
                var msg = await Response().Pending(strs.queue_stopped(Format.Code(prefix + "play"))).SendAsync();
                msg.DeleteAfter(10, _logService);
            }
        }
        catch
        {
            // ignored
        }
    }

    private async Task MoveToIndex(int index)
    {
        if (--index < 0)
            return;

        var succ = await QueuePreconditionInternalAsync();
        if (!succ)
            return;

        var mp = await _service.GetOrCreateMusicPlayerAsync((ITextChannel)ctx.Channel);
        _service.AttachProxy(ctx.Guild.Id);

        mp.MoveTo(index);
    }

    // join vc
    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Join([Leftover] IVoiceChannel voiceChannel = null)
    {
        var vcId = voiceChannel?.Id ?? ((IGuildUser)ctx.User).VoiceChannel?.Id;

        if (vcId is null)
        {
            await Response().Error(strs.must_be_in_voice).SendAsync();
            return;
        }

        await _service.JoinVoiceChannelAsync(ctx.Guild.Id, vcId.Value);

        if (voiceChannel is not null)
            await Response().Confirm(strs.joined_voice(Format.Bold(voiceChannel.Name))).SendAsync();
    }

    // leave vc (destroy)
    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Destroy()
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        await _service.LeaveVoiceChannelAsync(ctx.Guild.Id);
    }

    // play - no args = next
    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(2)]
    public Task Play()
        => Next();

    // play - index = skip to that index
    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(1)]
    public Task Play(int index)
        => MoveToIndex(index);

    // play - query = q(query)
    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(0)]
    public Task Play([Leftover] string query)
        => QueueByQuery(query);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task Queue([Leftover] string query)
        => QueueByQuery(query);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task QueueNext([Leftover] string query)
        => QueueByQuery(query, true);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Volume(int vol)
    {
        if (vol is < 0 or > 100)
        {
            await Response().Error(strs.volume_input_invalid).SendAsync();
            return;
        }

        var valid = await ValidateAsync();
        if (!valid)
            return;

        await _service.SetVolumeAsync(ctx.Guild.Id, vol);
        await Response().Confirm(strs.volume_set(vol)).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Next()
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        var success = await _service.PlayAsync(ctx.Guild.Id, ((IGuildUser)ctx.User).VoiceChannel.Id);
        if (!success)
            await Response().Error(strs.no_player).SendAsync();
    }

    // list queue, relevant page
    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task ListQueue()
    {
        // show page with the current track
        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        await ListQueue((mp.CurrentIndex / LQ_ITEMS_PER_PAGE) + 1);
    }

    // list queue, specify page
    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task ListQueue(int page)
    {
        if (--page < 0)
            return;

        IReadOnlyCollection<IQueuedTrackInfo> tracks;
        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp) || (tracks = mp.GetQueuedTracks()).Count == 0)
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        EmbedBuilder PrintAction(IReadOnlyList<IQueuedTrackInfo> tracks, int curPage)
        {
            var desc = string.Empty;
            var current = mp.GetCurrentTrack(out var currentIndex);
            if (current is not null)
                desc = $"`🔊` {current.PrettyFullName()}\n\n" + desc;

            var repeatType = mp.Repeat;
            var add = string.Empty;
            if (mp.IsStopped)
                add += Format.Bold(GetText(strs.queue_stopped(Format.Code(prefix + "play")))) + "\n";
            // var mps = mp.MaxPlaytimeSeconds;
            // if (mps > 0)
            //     add += Format.Bold(GetText(strs.song_skips_after(TimeSpan.FromSeconds(mps).ToString("HH\\:mm\\:ss")))) + "\n";
            if (repeatType == PlayerRepeatType.Track)
                add += "🔂 " + GetText(strs.repeating_track) + "\n";
            else
            {
                if (mp.AutoPlay && repeatType == PlayerRepeatType.None)
                    add += "↪ " + GetText(strs.autoplaying) + "\n";
                // if (mp.FairPlay && !mp.Autoplay)
                //     add += " " + GetText(strs.fairplay) + "\n";
                if (repeatType == PlayerRepeatType.Queue)
                    add += "🔁 " + GetText(strs.repeating_queue) + "\n";
            }


            desc += tracks
                .Select((v, index) =>
                {
                    index += LQ_ITEMS_PER_PAGE * curPage;
                    if (index == currentIndex)
                        return $"**⇒**`{index + 1}.` {v.PrettyFullName()}";

                    return $"`{index + 1}.` {v.PrettyFullName()}";
                })
                .Join('\n');

            if (!string.IsNullOrWhiteSpace(add))
                desc = add + "\n" + desc;

            var embed = CreateEmbed()
                .WithAuthor(
                    GetText(strs.player_queue(curPage + 1, (tracks.Count / LQ_ITEMS_PER_PAGE) + 1)),
                    MUSIC_ICON_URL)
                .WithDescription(desc)
                .WithFooter(
                    $"  {mp.PrettyVolume()}  |  🎶 {tracks.Count}  |  ⌛ {mp.PrettyTotalTime()}  ")
                .WithOkColor();

            return embed;
        }

        await Response()
            .Paginated()
            .Items(tracks)
            .PageSize(LQ_ITEMS_PER_PAGE)
            .CurrentPage(page)
            .AddFooter(false)
            .Page(PrintAction)
            .SendAsync();
    }

    // search
    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task QueueSearch([Leftover] string query)
    {
        _ = ctx.Channel.TriggerTypingAsync();

        var videos = await _service.SearchVideosAsync(query);

        if (videos.Count == 0)
        {
            await Response().Error(strs.track_not_found).SendAsync();
            return;
        }


        var embeds = videos.Select((x, i) => CreateEmbed()
                .WithOkColor()
                .WithThumbnailUrl(x.Thumbnail)
                .WithDescription($"`{i + 1}.` {Format.Bold(x.Title)}\n\t{x.Url}"))
            .ToList();

        var msg = await Response()
            .Text(WithPromptReplyHint(GetText(strs.queue_search_results)))
            .Embeds(embeds)
            .SendAsync();

        try
        {
            var input = await GetUserInputAsync(ctx.User.Id, ctx.Channel.Id, str => int.TryParse(str, out _));
            if (input is null || !int.TryParse(input, out var index) || (index -= 1) < 0 || index >= videos.Count)
            {
                _logService.AddDeleteIgnore(msg.Id);
                try
                {
                    await msg.DeleteAsync();
                }
                catch
                {
                }

                return;
            }

            query = videos[index].Url;

            await Play(query);
        }
        finally
        {
            _logService.AddDeleteIgnore(msg.Id);
            try
            {
                await msg.DeleteAsync();
            }
            catch
            {
            }
        }
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(1)]
    public async Task TrackRemove(int index)
    {
        if (index < 1)
        {
            await Response().Error(strs.removed_track_error).SendAsync();
            return;
        }

        var valid = await ValidateAsync();
        if (!valid)
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        if (!mp.TryRemoveTrackAt(index - 1, out var track))
        {
            await Response().Error(strs.removed_track_error).SendAsync();
            return;
        }

        var embed = CreateEmbed()
            .WithAuthor(GetText(strs.removed_track) + " #" + index, MUSIC_ICON_URL)
            .WithDescription(track.PrettyName())
            .WithFooter(track.PrettyInfo())
            .WithErrorColor();

        await _service.SendToOutputAsync(ctx.Guild.Id, embed);
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(0)]
    public async Task TrackRemove(All _ = All.All)
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        mp.Clear();
        await Response().Confirm(strs.queue_cleared).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Stop()
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        mp.Stop();
    }

    private PlayerRepeatType InputToDbType(InputRepeatType type)
        => type switch
        {
            InputRepeatType.None => PlayerRepeatType.None,
            InputRepeatType.Queue => PlayerRepeatType.Queue,
            InputRepeatType.Track => PlayerRepeatType.Track,
            _ => PlayerRepeatType.Queue
        };

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task QueueRepeat(InputRepeatType type = InputRepeatType.Queue)
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        await _service.SetRepeatAsync(ctx.Guild.Id, InputToDbType(type));

        if (type == InputRepeatType.None)
            await Response().Confirm(strs.repeating_none).SendAsync();
        else if (type == InputRepeatType.Queue)
            await Response().Confirm(strs.repeating_queue).SendAsync();
        else
            await Response().Confirm(strs.repeating_track).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task Repeat()
        => ToggleRepeatInternalAsync(PlayerRepeatType.Track);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task Loop()
        => ToggleRepeatInternalAsync(PlayerRepeatType.Queue);

    private async Task ToggleRepeatInternalAsync(PlayerRepeatType mode)
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        var newValue = await _service.ToggleRepeatAsync(ctx.Guild.Id, mode);
        if (newValue == PlayerRepeatType.Track)
            await Response().Confirm(strs.repeating_track).SendAsync();
        else if (newValue == PlayerRepeatType.Queue)
            await Response().Confirm(strs.repeating_queue).SendAsync();
        else
            await Response().Confirm(strs.repeating_none).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Previous()
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        var success = await _service.PreviousAsync(ctx.Guild.Id, ((IGuildUser)ctx.User).VoiceChannel.Id);
        if (!success)
            await Response().Error(strs.no_player).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Pause()
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp) || mp.GetCurrentTrack(out _) is null)
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        mp.TogglePause();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task Radio(string radioLink)
        => QueueByQuery(radioLink, false, MusicPlatform.Radio);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [OwnerOnly]
    [NoManagedBot]
    public Task Local([Leftover] string path)
        => QueueByQuery(path, false, MusicPlatform.Local);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [OwnerOnly]
    [NoManagedBot]
    public async Task LocalPlaylist([Leftover] string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return;

        var user = (IGuildUser)ctx.User;
        var voiceChannelId = user.VoiceChannel?.Id;

        if (voiceChannelId is null)
        {
            await Response().Error(strs.must_be_in_voice).SendAsync();
            return;
        }

        _ = ctx.Channel.TriggerTypingAsync();

        var botUser = await ctx.Guild.GetCurrentUserAsync();
        await _service.EnsureVoiceChannelAsync(ctx.Guild.Id, voiceChannelId!.Value);

        if (botUser.VoiceChannel?.Id != voiceChannelId)
        {
            await Response().Error(strs.not_with_bot_in_voice).SendAsync();
            return;
        }

        var mp = await _service.GetOrCreateMusicPlayerAsync((ITextChannel)ctx.Channel);

        await _service.EnqueueDirectoryAsync(mp,
            dirPath,
            ctx.User.ToString(),
            _policy.CanReachLocalNetwork(_creds, ctx.Message));

        await Response().Confirm(strs.dir_queue_complete).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task TrackMove(int from, int to)
    {
        if (--from < 0 || --to < 0 || from == to)
        {
            await Response().Error(strs.invalid_input).SendAsync();
            return;
        }

        var valid = await ValidateAsync();
        if (!valid)
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        var track = mp.MoveTrack(from, to);
        if (track is null)
        {
            await Response().Error(strs.invalid_input).SendAsync();
            return;
        }

        var embed = CreateEmbed()
            .WithTitle(track.Title.TrimTo(65))
            .WithAuthor(GetText(strs.track_moved), MUSIC_ICON_URL)
            .AddField(GetText(strs.from_position), $"#{from + 1}", true)
            .AddField(GetText(strs.to_position), $"#{to + 1}", true)
            .WithOkColor();

        if (Uri.IsWellFormedUriString(track.Url, UriKind.Absolute))
            embed.WithUrl(track.Url);

        await Response().Embed(embed).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Playlist([Leftover] string playlistQuery)
    {
        if (string.IsNullOrWhiteSpace(playlistQuery))
            return;

        var succ = await QueuePreconditionInternalAsync();
        if (!succ)
            return;

        var mp = await _service.GetOrCreateMusicPlayerAsync((ITextChannel)ctx.Channel);
        _service.AttachProxy(ctx.Guild.Id);

        _ = ctx.Channel.TriggerTypingAsync();


        var queued = await _service.EnqueueYoutubePlaylistAsync(mp, playlistQuery, ctx.User.ToString());
        if (queued.Status == MusicAddStatus.QueueFull)
        {
            await Response().Error(strs.queue_full(mp.MaxQueueSize)).SendAsync();
            return;
        }

        if (queued.Added == 0)
        {
            await Response().Error(strs.no_search_results).SendAsync();
            return;
        }

        await ctx.OkAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task NowPlaying()
    {
        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp) || mp.GetCurrentTrack(out _) is not { } currentTrack)
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        var embed = CreateEmbed()
            .WithOkColor()
            .WithAuthor(GetText(strs.now_playing), MUSIC_ICON_URL)
            .WithDescription(currentTrack.PrettyName())
            .WithThumbnailUrl(currentTrack.Thumbnail)
            .WithFooter(
                $"{mp.PrettyVolume()} | {mp.PrettyTotalTime()} | {currentTrack.Platform} | {currentTrack.Queuer}");

        await Response().Embed(embed).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task QueueShuffle()
    {
        var valid = await ValidateAsync();
        if (!valid)
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        mp.ShuffleQueue();
        await Response().Confirm(strs.queue_shuffled).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task QueueFind([Leftover] string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return;

        if (!_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp))
        {
            await Response().Error(strs.no_player).SendAsync();
            return;
        }

        var results = mp.SearchQueue(query);
        if (results.Count == 0)
        {
            await Response().Error(strs.queue_find_no_results).SendAsync();
            return;
        }

        var desc = results
            .Select(static x => $"`{x.Index + 1}.` {x.Track.PrettyFullName()}")
            .Join('\n');

        var embed = CreateEmbed()
            .WithOkColor()
            .WithAuthor(GetText(strs.queue_find_results(results.Count)), MUSIC_ICON_URL)
            .WithDescription(desc);

        await Response().Embed(embed).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.ManageMessages)]
    public async Task SetMusicChannel()
    {
        await _service.SetMusicChannelAsync(ctx.Guild.Id, ctx.Channel.Id);

        await Response().Confirm(strs.set_music_channel).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.ManageMessages)]
    public async Task UnsetMusicChannel()
    {
        await _service.SetMusicChannelAsync(ctx.Guild.Id, null);

        await Response().Confirm(strs.unset_music_channel).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task AutoDisconnect()
    {
        var newState = await _service.ToggleAutoDisconnectAsync(ctx.Guild.Id);

        if (newState)
            await Response().Confirm(strs.autodc_enable).SendAsync();
        else
            await Response().Confirm(strs.autodc_disable).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task QueueAutoPlay()
    {
        var newValue = await _service.ToggleQueueAutoPlayAsync(ctx.Guild.Id);
        if (newValue)
            await Response().Confirm(strs.music_autoplay_on).SendAsync();
        else
            await Response().Confirm(strs.music_autoplay_off).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task QueueFairplay()
    {
        var newValue = await _service.FairplayAsync(ctx.Guild.Id);
        if (newValue)
            await Response().Confirm(strs.music_fairplay).SendAsync();
        else
            await Response().Error(strs.no_player).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task WrongSong()
    {
        var removed = await _service.RemoveLastQueuedTrackAsync(ctx.Guild.Id);

        if (removed is null)
        {
            await Response().Error(strs.no_last_queued_found).SendAsync();
        }
        else
        {
            await Response().Confirm(strs.wrongsong_success(removed.Title.TrimTo(30))).SendAsync();
        }
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Lyrics([Leftover] string name = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            if (_service.TryGetMusicPlayer(ctx.Guild.Id, out var mp)
                && mp.GetCurrentTrack(out _) is { } currentTrack)
            {
                name = currentTrack.Title;
            }
            else
            {
                return;
            }
        }

        var tracks = await _lyricsService.SearchTracksAsync(name);

        if (tracks.Count == 0)
        {
            await Response().Error(strs.no_lyrics_found).SendAsync();
            return;
        }

        var embed = CreateEmbed()
            .WithDescription(PromptReplyHintOrNull())
            .WithFooter("type 1-5 to select");

        for (var i = 0; i <= 5 && i < tracks.Count; i++)
        {
            var item = tracks[i];
            embed.AddField($"`{(i + 1)}`. {item.Author}", item.Title, false);
        }

        await Response()
            .Embed(embed)
            .SendAsync();

        var input = await GetUserInputAsync(ctx.User.Id, ctx.Channel.Id, str => int.TryParse(str, out _));

        if (input is null)
            return;

        var index = int.Parse(input) - 1;
        if (index < 0 || index > 4)
        {
            return;
        }

        var track = tracks[index];
        var lyrics = await _lyricsService.GetLyricsAsync(track.Id);

        if (string.IsNullOrWhiteSpace(lyrics))
        {
            await Response().Error(strs.no_lyrics_found).SendAsync();
            return;
        }

        await Response()
            .Embed(CreateEmbed()
                .WithOkColor()
                .WithAuthor(track.Author)
                .WithTitle(track.Title)
                .WithDescription(lyrics))
            .SendAsync();
    }
}