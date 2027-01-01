using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Common.Fluxer;
using NSubstitute;
using System;
using System.Threading.Tasks;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Utility.Services;
using NadekoBot.Tests.Waifu;
using NUnit.Framework;

namespace NadekoBot.Tests.Utility;

public class RemindServiceTests
{
    private const ulong GUILD_ID = 111;
    private const ulong USER_ID = 444;

    private TestDbService _db = null!;
    private RemindService _svc = null!;

    [SetUp]
    public void Setup()
    {
        _db = new TestDbService();
        _svc = new RemindService(null!, _db, Substitute.For<IBotCreds>(), null!, Substitute.For<IPubSub>());
    }

    [TearDown]
    public void TearDown()
        => _db.Dispose();

    private Task<bool> AddAsync(ulong userId, ulong guildId, ReminderType type = ReminderType.User)
        => _svc.AddReminderAsync(userId, 1, guildId, false, DateTime.UtcNow.AddDays(1), "hi", type);

    [Test]
    public async Task Add_StopsAtTheMemberAndServerLimits_AndDmRemindersHaveOnlyTheMemberLimit()
    {
        for (var i = 0; i < RemindService.MAX_REMINDERS_PER_USER; i++)
            Assert.That(await AddAsync(USER_ID, GUILD_ID), Is.True);

        Assert.That(await AddAsync(USER_ID, GUILD_ID), Is.False);
        Assert.That(await AddAsync(USER_ID, GUILD_ID, ReminderType.Timely), Is.True);

        var added = RemindService.MAX_REMINDERS_PER_USER;
        for (var user = 1UL; added < RemindService.MAX_REMINDERS_PER_SERVER; user++)
        {
            for (var i = 0; i < RemindService.MAX_REMINDERS_PER_USER && added < RemindService.MAX_REMINDERS_PER_SERVER; i++, added++)
                Assert.That(await AddAsync(user, GUILD_ID), Is.True);
        }

        Assert.That(await AddAsync(9999, GUILD_ID), Is.False);
        Assert.That(await AddAsync(9999, GUILD_ID + 1), Is.True);

        // Every DM reminder has server id 0, so a server limit there would let a few members block DM reminders for all.
        var dmAdded = 0;
        for (var user = 100_000UL; dmAdded <= RemindService.MAX_REMINDERS_PER_SERVER; user++)
        {
            for (var i = 0; i < RemindService.MAX_REMINDERS_PER_USER; i++, dmAdded++)
                Assert.That(await AddAsync(user, 0), Is.True);

            Assert.That(await AddAsync(user, 0), Is.False);
        }

        // A due reminder stays in the database while Fluxer is offline. Discord deletes it before it sends it.
        foreach (var (totalShards, guildId, kept) in new[] { (1, 1UL << 22, 0), (FluxerCreds.FLUXER_SHARDS, FluxerIdMap.PREFIX + 1, 1) })
        {
            await using var ctx = _db.GetDbContext();
            await ctx.GetTable<Reminder>().DeleteAsync();
            await _svc.AddReminderAsync(USER_ID, 1, guildId, false, DateTime.UtcNow.AddMinutes(-1), "due", ReminderType.Timely);

            var creds = Substitute.For<IBotCreds>();
            creds.TotalShards.Returns(totalShards);
            await new RemindService(new DiscordSocketClient(), _db, creds, null!, Substitute.For<IPubSub>()).OnReadyAsync();
            await Task.Delay(500);
            Assert.That(await ctx.GetTable<Reminder>().CountAsyncLinqToDB(), Is.EqualTo(kept));
        }
    }

    // A reminder the loop does not wait for must be one the delete takes, or the loop spins until it is due.
    [Test]
    public void ReminderWait_IsZeroForEveryReminderInTheDueWindow()
    {
        var now = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);

        Assert.That(RemindService.GetReminderWait(now.AddSeconds(-1), now), Is.EqualTo(TimeSpan.Zero));
        Assert.That(RemindService.GetReminderWait(now.AddSeconds(1), now), Is.EqualTo(TimeSpan.Zero));
        Assert.That(RemindService.GetReminderWait(now.AddSeconds(2), now), Is.EqualTo(TimeSpan.Zero));
        Assert.That(RemindService.GetReminderWait(now.AddMinutes(5), now), Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(RemindService.GetReminderWait(now.AddDays(90), now), Is.EqualTo(TimeSpan.FromDays(30)));
    }

    [Test]
    public void Parse_ReadsClockTimesAndDates_AndKeepsTheRelativeForms()
    {
        var cases = new (string Input, LocalRemindTime Expected)[]
        {
            ("18:30 x", new(18, 30, null, null, null)),
            ("6pm x", new(18, 0, null, null, null)),
            ("6:30PM x", new(18, 30, null, null, null)),
            ("AT 6 pm x", new(18, 0, null, null, null)),
            ("12am x", new(0, 0, null, null, null)),
            ("12pm x", new(12, 0, null, null, null)),
            ("on 24.12 x", new(0, 0, 24, 12, null)),
            ("24.12.2026 x", new(0, 0, 24, 12, 2026)),
            ("24.12.26 x", new(0, 0, 24, 12, 2026)),
            ("18:30 24.12 x", new(18, 30, 24, 12, null)),
            ("24.12 6pm x", new(18, 0, 24, 12, null)),
            ("2026-12-24 x", new(0, 0, 24, 12, 2026)),
            ("2026-12-24 18:30 x", new(18, 30, 24, 12, 2026)),
            ("2026-12-24T18:30 x", new(18, 30, 24, 12, 2026)),
        };

        foreach (var (input, expected) in cases)
        {
            Assert.That(RemindService.TryParseRemindMessage(input, out var obj), Is.True, input);
            Assert.That(obj.Local, Is.EqualTo(expected), input);
            Assert.That(obj.What, Is.EqualTo("x"), input);
        }

        Assert.That(RemindService.TryParseRemindMessage("in 2h 30m buy milk", out var rel), Is.True);
        Assert.That(rel.Local, Is.Null);
        Assert.That(rel.Time, Is.EqualTo(new TimeSpan(2, 30, 0)));
        Assert.That(rel.What, Is.EqualTo("buy milk"));

        Assert.That(RemindService.TryParseRemindMessage("1d5h x", out rel), Is.True);
        Assert.That(rel.Time, Is.EqualTo(new TimeSpan(1, 5, 0, 0)));

        foreach (var bad in new[] { "25:00 x", "13pm x", "31.04 x", "24.13 x", "18:30", "2026-02-30 x" })
            Assert.That(RemindService.TryParseRemindMessage(bad, out _), Is.False, bad);
    }

    [Test]
    public void ResolveLocalTime_UsesTheAuthorsZone_RollsOver_AndRefusesBadTimes()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

        // 13:00 in Berlin (CET, UTC+1), 07:00 in New York (EST, UTC-5), 17:30 in Kolkata (UTC+5:30)
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

        RemindTimeError Resolve(LocalRemindTime spec, TimeZoneInfo zone, out DateTime when)
            => RemindService.ResolveLocalTime(spec, zone, now, out when);

        DateTime Utc(int y, int mo, int d, int h, int mi)
            => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

        Assert.That(Resolve(new(18, 30, null, null, null), berlin, out var when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2026, 12, 5, 17, 30)));

        // 12:30 UTC is still ahead, but 12:30 in Berlin has passed, so it is tomorrow
        Assert.That(Resolve(new(12, 30, null, null, null), berlin, out when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2026, 12, 6, 11, 30)));

        Assert.That(Resolve(new(18, 0, null, null, null), newYork, out when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2026, 12, 5, 23, 0)));

        Assert.That(Resolve(new(18, 30, null, null, null), kolkata, out when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2026, 12, 5, 13, 0)));

        Assert.That(Resolve(new(0, 0, 24, 12, null), berlin, out when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2026, 12, 23, 23, 0)));

        // 01.12 has passed this year
        Assert.That(Resolve(new(0, 0, 1, 12, null), berlin, out when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2027, 11, 30, 23, 0)));

        // the second, standard-time 02:30 of the night when the clock goes back
        Assert.That(Resolve(new(2, 30, 31, 10, 2027), berlin, out when), Is.EqualTo(RemindTimeError.None));
        Assert.That(when, Is.EqualTo(Utc(2027, 10, 31, 1, 30)));

        // the clock jumps from 02:00 to 03:00
        Assert.That(Resolve(new(2, 30, 28, 3, 2027), berlin, out _), Is.EqualTo(RemindTimeError.InvalidTime));
        Assert.That(Resolve(new(0, 0, 24, 12, 2025), berlin, out _), Is.EqualTo(RemindTimeError.Passed));
        Assert.That(Resolve(new(0, 0, 24, 12, 2027), berlin, out _), Is.EqualTo(RemindTimeError.TooFar));
        Assert.That(Resolve(new(0, 0, 29, 2, null), berlin, out _), Is.EqualTo(RemindTimeError.InvalidDate));
    }
}
