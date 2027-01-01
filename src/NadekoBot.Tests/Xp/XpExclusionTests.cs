#nullable enable
using System;
using System.Threading.Tasks;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Xp;
using NadekoBot.Modules.Xp.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Xp;

public sealed class XpExclusionTests
{
    private const ulong GUILD_ID = 111;
    private const ulong OTHER_GUILD_ID = 222;
    private const ulong CHANNEL_ID = 333;
    private const ulong THREAD_ID = 444;

    private TestDbService _db = null!;
    private XpExclusionService _svc = null!;
    private XpRateService _rates = null!;

    [SetUp]
    public void SetUp()
    {
        _db = new TestDbService();
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var shardData = new ShardData(Substitute.For<DiscordSocketClient>(), creds);
        _svc = new XpExclusionService(_db, shardData);
        _rates = new XpRateService(_db,
            shardData,
            new XpConfigService(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false)));
    }

    [TearDown]
    public void TearDown()
        => _db.Dispose();

    [Test]
    public async Task RoleExclusionsFollowTheTogglesAndLoadPerServer_AndEachRateTypeResetsAndAppliesInThreads()
    {
        await _svc.ToggleExclusionAsync(GUILD_ID, XpExcludedItemType.User, 5);
        Assert.That(_svc.HasRoleExclusions(GUILD_ID), Is.False);

        await _svc.ToggleExclusionAsync(GUILD_ID, XpExcludedItemType.Role, 1);
        await _svc.ToggleExclusionAsync(GUILD_ID, XpExcludedItemType.Role, 2);
        await _svc.ToggleExclusionAsync(GUILD_ID, XpExcludedItemType.Role, 1);

        Assert.That(_svc.HasRoleExclusions(GUILD_ID), Is.True);
        Assert.That(_svc.IsExcluded(GUILD_ID, XpExcludedItemType.Role, 2), Is.True);
        Assert.That(_svc.HasRoleExclusions(OTHER_GUILD_ID), Is.False);

        await _svc.ToggleExclusionAsync(GUILD_ID, XpExcludedItemType.Role, 2);
        Assert.That(_svc.HasRoleExclusions(GUILD_ID), Is.False);

        await using (var ctx = _db.GetDbContext())
        {
            await ctx.GetTable<XpExcludedItem>().InsertAsync(() => new() { GuildId = GUILD_ID, ItemType = XpExcludedItemType.Role, ItemId = 1 });
            await ctx.GetTable<XpExcludedItem>().InsertAsync(() => new() { GuildId = OTHER_GUILD_ID, ItemType = XpExcludedItemType.User, ItemId = 5 });
        }

        await _svc.OnReadyAsync();

        Assert.That(_svc.HasRoleExclusions(GUILD_ID), Is.True);
        Assert.That(_svc.IsExcluded(GUILD_ID, XpExcludedItemType.Role, 1), Is.True);
        Assert.That(_svc.HasRoleExclusions(OTHER_GUILD_ID), Is.False);
        Assert.That(_svc.IsExcluded(OTHER_GUILD_ID, XpExcludedItemType.User, 5), Is.True);

        var types = Enum.GetValues<XpRateType>();
        var defaults = Array.ConvertAll(types, Rate);
        foreach (var type in types)
        {
            await _rates.SetGuildXpRateAsync(GUILD_ID, type, 100, 1);
            await _rates.SetChannelXpRateAsync(GUILD_ID, type, CHANNEL_ID, 200, 1);
        }

        Assert.That(Array.ConvertAll(types, Rate), Is.All.Property(nameof(XpRate.Amount)).EqualTo(200));
        Assert.That(Array.ConvertAll(types, ThreadRate), Is.All.Property(nameof(XpRate.Amount)).EqualTo(200));

        await _rates.SetChannelXpRateAsync(GUILD_ID, XpRateType.Image, THREAD_ID, 0, 1);
        Assert.That(ThreadRate(XpRateType.Image).IsExcluded(), Is.True);
        await _rates.ResetChannelXpRateAsync(GUILD_ID, THREAD_ID);

        Assert.That(await _rates.ResetChannelXpRateAsync(GUILD_ID, CHANNEL_ID), Is.True);
        var afterChannelReset = Array.ConvertAll(types, Rate);
        Assert.That(Array.ConvertAll(types, ThreadRate), Is.EqualTo(afterChannelReset));

        Assert.That(await _rates.ResetGuildXpRateAsync(GUILD_ID), Is.True);
        var afterServerReset = Array.ConvertAll(types, Rate);

        Assert.Multiple(() =>
        {
            Assert.That(afterChannelReset, Is.All.Property(nameof(XpRate.Amount)).EqualTo(100));
            Assert.That(afterServerReset, Is.EqualTo(defaults));
        });

        XpRate Rate(XpRateType type)
            => _rates.GetXpRate(type, GUILD_ID, CHANNEL_ID).Rate;

        XpRate ThreadRate(XpRateType type)
            => _rates.GetMessageXpRate(type, GUILD_ID, THREAD_ID, CHANNEL_ID);
    }
}
