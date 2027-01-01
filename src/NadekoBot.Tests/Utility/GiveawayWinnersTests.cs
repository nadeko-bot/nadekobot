using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Db.Models;
using NadekoBot.Extensions;
using NadekoBot.Modules.Utility;
using NadekoBot.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Utility;

public class GiveawayWinnersTests
{
    private const ulong GUILD_ID = 111;
    private const ulong OTHER_GUILD_ID = 222;
    private const ulong MESSAGE_ID = 333;

    private TestDbService _db = null!;
    private MemoryCache _cache = null!;
    private GiveawayService _svc = null!;

    [SetUp]
    public void Setup()
    {
        _db = new TestDbService();
        _cache = new MemoryCache(new MemoryCacheOptions());

        _svc = new GiveawayService(_db,
            Substitute.For<IBotCreds>(),
            Substitute.For<DiscordSocketClient>(),
            Substitute.For<IMessageSenderService>(),
            Substitute.For<IBotStrings>(),
            Substitute.For<ILocalization>(),
            _cache);
    }

    [TearDown]
    public void TearDown()
    {
        _cache.Dispose();
        _db.Dispose();
    }

    [Test]
    public async Task WinnerCountAndPicks_StayInRangeAndRerollPicksSomeoneElse()
    {
        Assert.That(GiveawayService.TryParseWinnerCount("3w", out var three) && three == 3, Is.True);
        Assert.That(GiveawayService.TryParseWinnerCount($"{GiveawayService.MAX_WINNERS}W", out _), Is.True);

        foreach (var bad in new[] { "0w", $"{GiveawayService.MAX_WINNERS + 1}w", "w", "3", "-3w", "3x", "Nitro" })
            Assert.That(GiveawayService.TryParseWinnerCount(bad, out _), Is.False, bad);

        var id = await _svc.StartGiveawayAsync(GUILD_ID, 1, MESSAGE_ID, TimeSpan.FromHours(1), "prize", 3);
        Assert.That(id, Is.Not.Null);

        for (ulong userId = 1; userId <= 4; userId++)
            _svc.QueueReaction(true, MESSAGE_ID, userId, $"user{userId}");

        var participants = Enumerable.Range(1, 5)
                                     .Select(x => new GiveawayUser { UserId = (ulong)x })
                                     .ToList();
        var winners = GiveawayService.PickWinners(participants, 3, new NadekoRandom());
        Assert.That(winners.Select(x => x.UserId).Distinct().Count(), Is.EqualTo(3));
        Assert.That(participants.Select(x => x.UserId).Intersect(winners.Select(x => x.UserId)), Is.Empty);
        Assert.That(participants, Has.Count.EqualTo(2));

        // more winners than entries picks everyone once
        Assert.That(GiveawayService.PickWinners(participants, 3, new NadekoRandom()), Has.Length.EqualTo(2));

        Assert.That(await _svc.EndGiveawayAsync(GUILD_ID, id!.Value), Is.True);
        Assert.That(await _svc.RerollGiveawayAsync(OTHER_GUILD_ID, id.Value), Is.False);
        // 4 entries, 3 winners: one entry is left for a reroll
        Assert.That(await _svc.RerollGiveawayAsync(GUILD_ID, id.Value), Is.True);
        Assert.That(await _svc.RerollGiveawayAsync(GUILD_ID, id.Value), Is.False);
    }

    [Test]
    public async Task ReactionsAndStarts_KeepTheNewestChoiceAndTheServerLimit()
    {
        var id = await _svc.StartGiveawayAsync(GUILD_ID, 1, MESSAGE_ID, TimeSpan.FromHours(1), "prize");
        Assert.That(id, Is.Not.Null);

        const string name = "o'neil \"x\" \U0001F389";
        _svc.QueueReaction(true, MESSAGE_ID, 1, name);
        _svc.QueueReaction(true, MESSAGE_ID, 1, name);
        _svc.QueueReaction(true, MESSAGE_ID, 2, "user2");
        _svc.QueueReaction(false, MESSAGE_ID, 2, "user2");
        _svc.QueueReaction(true, MESSAGE_ID, 2, "user2");
        _svc.QueueReaction(true, MESSAGE_ID, 3, "user3");
        _svc.QueueReaction(false, MESSAGE_ID, 3, "user3");
        _svc.QueueReaction(true, MESSAGE_ID, 4, "user4");
        _svc.QueueReaction(true, MESSAGE_ID + 100, 5, "not a giveaway");
        Assert.That(await _svc.FlushReactionsAsync(), Is.True);
        Assert.That((await GetEntriesAsync()).Select(x => x.UserId), Is.EqualTo(new ulong[] { 1, 2, 4 }));

        // the same choices again, now against saved rows
        _svc.QueueReaction(true, MESSAGE_ID, 1, name);
        _svc.QueueReaction(false, MESSAGE_ID, 4, "user4");
        _svc.QueueReaction(false, MESSAGE_ID, 3, "user3");
        Assert.That(await _svc.FlushReactionsAsync(), Is.True);

        var entries = await GetEntriesAsync();
        Assert.That(entries.Select(x => x.UserId), Is.EqualTo(new ulong[] { 1, 2 }));
        Assert.That(entries.All(x => x.GiveawayId == id), Is.True);
        Assert.That(entries[0].Name, Is.EqualTo(name));

        // a failed save keeps the reactions for the next try
        var saved = new List<GiveawayReaction>();
        var fail = true;
        var queue = new GiveawayReactionQueue(batch =>
        {
            if (fail)
                throw new InvalidOperationException("busy");
            saved.AddRange(batch);
            return Task.CompletedTask;
        });
        var join = new GiveawayReaction(true, MESSAGE_ID, 1, name);
        queue.Enqueue(join);
        Assert.That(await queue.FlushAsync(TimeSpan.FromSeconds(10)), Is.False);
        fail = false;
        Assert.That(await queue.FlushAsync(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(saved, Is.EqualTo(new[] { join }));

        for (ulong i = 1; i <= 4; i++)
            Assert.That(await _svc.StartGiveawayAsync(GUILD_ID, 1, MESSAGE_ID + i, TimeSpan.FromHours(1), "prize"), Is.Not.Null);

        Assert.That(await _svc.StartGiveawayAsync(GUILD_ID, 1, MESSAGE_ID + 5, TimeSpan.FromHours(1), "prize"), Is.Null);
        Assert.That(await _svc.GetGiveawaysAsync(GUILD_ID), Has.Count.EqualTo(5));
        Assert.That(await _svc.StartGiveawayAsync(OTHER_GUILD_ID, 1, MESSAGE_ID + 6, TimeSpan.FromHours(1), "prize"), Is.Not.Null);
    }

    private async Task<List<GiveawayUser>> GetEntriesAsync()
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<GiveawayUser>().OrderBy(x => x.UserId).ToListAsyncLinqToDB();
    }
}
