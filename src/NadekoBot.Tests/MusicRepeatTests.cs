#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NadekoBot.Db;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Music;
using NadekoBot.Modules.Music.Resolvers;
using NadekoBot.Modules.Music.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests;

public sealed class MusicRepeatTests
{
    private const ulong GUILD = 7;

    private TestDbService _db = null!;
    private DiscordSocketClient _client = null!;
    private MusicService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _db = new TestDbService();
        _client = new DiscordSocketClient();
        _service = new MusicService(null!, null!, _db, null!, null!, _client, null!, null!, null!, null!, null!, null!,
            null!);
    }

    [TearDown]
    public void TearDown()
    {
        _client.Dispose();
        _db.Dispose();
    }

    [Test]
    public async Task RepeatAndLoop_ToggleOneSetting_NewServerDoesNotRepeat_AndAutoplayTurnsRepeatOff()
    {
        Assert.That((await _service.GetSavedSettingsAsync(GUILD)).PlayerRepeat, Is.EqualTo(PlayerRepeatType.None));

        await using (var ctx = _db.GetDbContext())
        {
            await ctx.Set<MusicPlayerSettings>().ForGuildAsync(GUILD);
            await ctx.SaveChangesAsync();
        }

        Assert.That(await ReadRepeatInternalAsync(), Is.EqualTo(PlayerRepeatType.None));

        Assert.That(await _service.ToggleRepeatAsync(GUILD, PlayerRepeatType.Track), Is.EqualTo(PlayerRepeatType.Track));
        Assert.That(await ReadRepeatInternalAsync(), Is.EqualTo(PlayerRepeatType.Track));

        Assert.That(await _service.ToggleRepeatAsync(GUILD, PlayerRepeatType.Queue), Is.EqualTo(PlayerRepeatType.Queue));
        Assert.That(await ReadRepeatInternalAsync(), Is.EqualTo(PlayerRepeatType.Queue));

        Assert.That(await _service.ToggleRepeatAsync(GUILD, PlayerRepeatType.Queue), Is.EqualTo(PlayerRepeatType.None));
        Assert.That(await ReadRepeatInternalAsync(), Is.EqualTo(PlayerRepeatType.None));
        Assert.That((await _service.GetSavedSettingsAsync(GUILD)).PlayerRepeat, Is.EqualTo(PlayerRepeatType.None));

        // While the queue repeats, autoplay never adds a song, so turning autoplay on must turn repeat off.
        await _service.SetRepeatAsync(GUILD, PlayerRepeatType.Queue);
        Assert.That(await _service.ToggleQueueAutoPlayAsync(GUILD), Is.True);
        Assert.That(await ReadAutoplayInternalAsync(), Is.EqualTo((true, PlayerRepeatType.None)));

        Assert.That(await _service.ToggleQueueAutoPlayAsync(GUILD), Is.False);
        Assert.That(await ReadAutoplayInternalAsync(), Is.EqualTo((false, PlayerRepeatType.None)));
    }

    [Test]
    public async Task AutoDisconnect_EndsAnIdlePlayerTwoMinutesAfterTheQueueEnds_AndNoOtherPlayer()
    {
        var time = new FakeTimeProvider();
        var channel = Substitute.For<ITextChannel>();
        channel.GuildId.Returns(GUILD);
        var ended = new SemaphoreSlim(0);
        var playing = new SemaphoreSlim(0);
        TaskCompletionSource<TimeSpan> song = null!;
        var local = Substitute.For<ILocalTrackResolver>();
        local.ResolveDurationAsync(Arg.Any<string>()).Returns(_ =>
        {
            playing.Release();
            return song.Task;
        });
        var service = new MusicService(new AyuVoiceStateService(_client), null!, _db,
            Substitute.For<IYoutubeResolverFactory>(), local, _client, null!, null!, null!, null!, null!, null!, null!, time);

        async Task<IMusicPlayer> NewPlayerAsync()
        {
            var mp = await service.GetOrCreateMusicPlayerAsync(channel);
            mp.SetProxy(Substitute.For<IVoiceProxy>());
            ((MusicPlayer)mp).OnQueueStopped += _ =>
            {
                ended.Release();
                return Task.CompletedTask;
            };
            return mp;
        }

        // The song plays until its duration arrives. Then the player skips it, because members cannot play local files.
        void Start(IMusicPlayer mp)
        {
            song = new(TaskCreationOptions.RunContinuationsAsynchronously);
            mp.EnqueueTrack(new SimpleTrackInfo("s", "", "", TimeSpan.Zero, MusicPlatform.Local, "/s.mp3"), "u");
        }

        async Task EndAsync()
        {
            Assert.That(await playing.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "the song did not start");
            song.SetResult(TimeSpan.FromMinutes(3));
            await WaitEndedAsync();
        }

        async Task WaitEndedAsync()
        {
            Assert.That(await ended.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "the queue did not end");
        }

        // The client of the test is not logged in, so each voice request fails.
        async Task FailVoiceAsync(Task request)
        {
            try
            {
                await request;
            }
            catch (InvalidOperationException)
            {
            }
        }

        bool IsCurrent(IMusicPlayer mp)
            => !mp.IsKilled && service.TryGetMusicPlayer(GUILD, out var current) && ReferenceEquals(current, mp);

        Assert.That(await service.ToggleAutoDisconnectAsync(GUILD), Is.True);
        var first = await NewPlayerAsync();
        Start(first);
        await EndAsync();
        time.Advance(TimeSpan.FromSeconds(119));
        Assert.That((IsCurrent(first), first.IsStopped), Is.EqualTo((true, true)));

        Start(first);
        Assert.That((first.IsStopped, first.CurrentIndex), Is.EqualTo((false, 1)), "a new song plays without .play");
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.That(IsCurrent(first), Is.True, "a song plays");

        await EndAsync();
        time.Advance(TimeSpan.FromSeconds(90));
        Assert.That(await service.GetOrCreateMusicPlayerAsync(channel), Is.SameAs(first));
        time.Advance(TimeSpan.FromSeconds(90));
        Assert.That(IsCurrent(first), Is.True, "a member adds a song which still resolves");
        await FailVoiceAsync(service.JoinVoiceChannelAsync(GUILD, 1));
        time.Advance(TimeSpan.FromSeconds(90));
        Assert.That(IsCurrent(first), Is.True, "a join starts the wait again");
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.That((first.IsKilled, service.TryGetMusicPlayer(GUILD, out _)), Is.EqualTo((true, false)));

        var second = await NewPlayerAsync();
        Start(second);
        await EndAsync();
        Assert.That(await service.ToggleAutoDisconnectAsync(GUILD), Is.False);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.That(IsCurrent(second), Is.True, "the setting is off");
        Start(second);
        Assert.That(second.IsStopped, Is.True, "without the setting, a stopped player waits for .play");

        Assert.That(await service.ToggleAutoDisconnectAsync(GUILD), Is.True);
        second.Next();
        await EndAsync();
        await FailVoiceAsync(service.LeaveVoiceChannelAsync(GUILD));

        var third = await NewPlayerAsync();
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.That((second.IsKilled, IsCurrent(third)), Is.EqualTo((true, true)), "the wait belonged to the old player");

        third.EnqueueTrack(new SimpleTrackInfo("no stream", "", "", TimeSpan.Zero, MusicPlatform.Radio), "u");
        await WaitEndedAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.That(third.IsKilled, Is.True, "a song without a stream stops the player");

        var fourth = await NewPlayerAsync();
        Start(fourth);
        await EndAsync();
        Start(fourth);
        Assert.That(await playing.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        fourth.Clear();
        song.SetResult(TimeSpan.FromMinutes(3));
        await WaitEndedAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.That(fourth.IsKilled, Is.True, "a clear during the second song ends the queue");

        var fifth = await NewPlayerAsync();
        Start(fifth);
        Assert.That(await playing.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        fifth.Stop();
        song.SetResult(TimeSpan.FromMinutes(3));
        Assert.That(await ended.WaitAsync(TimeSpan.FromSeconds(1)), Is.False, "the bot stays after .stop");
        await FailVoiceAsync(service.LeaveVoiceChannelAsync(GUILD));

        var sixth = await NewPlayerAsync();
        Start(sixth);
        for (var i = 0; i < 2; i++)
            sixth.EnqueueTrack(new SimpleTrackInfo("no stream", "", "", TimeSpan.Zero, MusicPlatform.Radio), "u");
        Assert.That(await playing.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        song.SetResult(TimeSpan.FromMinutes(3));
        Assert.That(await ended.WaitAsync(TimeSpan.FromSeconds(1)), Is.False);
        Assert.That((sixth.IsStopped, sixth.CurrentIndex), Is.EqualTo((true, 1)), "a failed song keeps the songs after it");
        sixth.Kill();
    }

    [Test]
    public void Queue_NextFollowsRepeat_AndPreviousWrapsFromFirstToLast()
    {
        var repeating = new MusicQueue();
        Assert.That(repeating.GetNext(true), Is.Null);

        repeating.Enqueue(Track("A"), "q", out _);
        Assert.That(repeating.GetNext(true), Is.Null, "the only track is already playing");

        repeating.Enqueue(Track("B"), "q", out _);
        Assert.That(repeating.GetNext(false)?.Title, Is.EqualTo("B"));

        repeating.Advance();
        Assert.That(repeating.GetNext(false), Is.Null);
        Assert.That(repeating.GetNext(true)?.Title, Is.EqualTo("A"));

        var queue = new MusicQueue();
        Assert.That(queue.TrySetPrevious(out _), Is.False);

        queue.Enqueue(Track("a"), "u", out _);
        Assert.That(queue.TrySetPrevious(out var only), Is.True);
        Assert.That(only, Is.EqualTo(0));

        queue.Enqueue(Track("b"), "u", out _);
        queue.Enqueue(Track("c"), "u", out _);

        Assert.That(queue.TrySetPrevious(out var wrapped), Is.True);
        Assert.That(wrapped, Is.EqualTo(2));
        Assert.That(queue.TrySetPrevious(out var back), Is.True);
        Assert.That(back, Is.EqualTo(1));
        Assert.That(queue.GetCurrent(out _)?.Title, Is.EqualTo("b"));
    }

    private static ITrackInfo Track(string title)
        => new RemoteTrackInfo(title, title, "https://example.com/" + title, string.Empty, TimeSpan.Zero,
            MusicPlatform.Youtube);

    private async Task<(bool AutoPlay, PlayerRepeatType Repeat)> ReadAutoplayInternalAsync()
    {
        await using var ctx = _db.GetDbContext();
        var settings = await ctx.GetTable<MusicPlayerSettings>()
                                .FirstAsyncLinqToDB(x => x.GuildId == GUILD);
        return (settings.AutoPlay, settings.PlayerRepeat);
    }

    private async Task<PlayerRepeatType> ReadRepeatInternalAsync()
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<MusicPlayerSettings>()
                        .Where(x => x.GuildId == GUILD)
                        .Select(x => x.PlayerRepeat)
                        .FirstAsyncLinqToDB();
    }
}
