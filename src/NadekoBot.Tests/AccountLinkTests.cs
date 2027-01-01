#nullable enable
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Common.Configs;
using NadekoBot.Common.Fluxer;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Gambling.Blackjack;
using NadekoBot.Modules.Games;
using NadekoBot.Modules.Utility.AccountLinking;
using NadekoBot.Modules.Waifus.Waifu.Db;
using NadekoBot.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests;

[TestFixture]
public sealed class AccountLinkTests
{
    private const ulong DISCORD = 100;
    private const ulong OTHER = 300;
    private const ulong FLUXER = FluxerIdMap.PREFIX + 200;
    private const ulong FLUXER_SERVER = FluxerIdMap.PREFIX + 900;

    [Test]
    public async Task Link_AddsUpBothAccountsOneTimeAndMovesLateData()
    {
        using var db = new TestDbService();
        var links = new AccountLinks();
        var cache = new MemoryBotCache();
        var clients = Substitute.ForPartsOf<PlatformClients>(null, null);
        clients.HasBoth.Returns(true);
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var svc = new AccountLinkService(db,
            cache,
            new EventPubSub(),
            links,
            new ShardData(Substitute.For<DiscordSocketClient>(), creds),
            clients,
            new BotConfigService(new YamlSeria(), new EventPubSub(), new BotPolicy(false)),
            new ServiceCollection().BuildServiceProvider());

        await using var ctx = db.GetDbContext();
        ctx.ChangeTracker.QueryTrackingBehavior = Microsoft.EntityFrameworkCore.QueryTrackingBehavior.NoTracking;
        foreach (var (id, currency, xp) in new[] { (DISCORD, 500L, 70L), (FLUXER, 40L, 5L), (OTHER, 1L, 1L) })
        {
            await ctx.GetTable<DiscordUser>().InsertAsync(() => new DiscordUser
            {
                UserId = id, Username = "name", CurrencyAmount = currency, TotalXp = xp, IsClubAdmin = false
            });
        }

        await ctx.GetTable<BankUser>().InsertAsync(() => new BankUser { UserId = DISCORD, Balance = 900 });
        await ctx.GetTable<BankUser>().InsertAsync(() => new BankUser { UserId = FLUXER, Balance = 30 });
        await ctx.GetTable<FishCatch>().InsertAsync(() => new FishCatch { UserId = DISCORD, FishId = 1, Count = 2, MaxStars = 1 });
        await ctx.GetTable<FishCatch>().InsertAsync(() => new FishCatch { UserId = FLUXER, FishId = 1, Count = 3, MaxStars = 4 });
        await ctx.GetTable<FishCatch>().InsertAsync(() => new FishCatch { UserId = FLUXER, FishId = 2, Count = 1, MaxStars = 1 });
        await ctx.GetTable<UserXpStats>().InsertAsync(() => new UserXpStats { UserId = FLUXER, GuildId = FLUXER_SERVER, Xp = 5 });

        // The Fluxer account manages the Discord account and is a fan of it. Nobody can do that to themselves.
        ctx.Add(new WaifuInfo { UserId = DISCORD, Price = 1000, ManagerUserId = FLUXER });
        ctx.Add(new WaifuInfo { UserId = FLUXER, Price = 5 });
        ctx.Add(new WaifuFan { UserId = FLUXER, WaifuUserId = DISCORD });
        ctx.Add(new WaifuFan { UserId = OTHER, WaifuUserId = FLUXER });
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();

        // The Fluxer account is in a club which banned the Discord account.
        var userIds = await ctx.GetTable<DiscordUser>().ToDictionaryAsyncLinqToDB(static x => x.UserId, static x => x.Id);
        ctx.Add(new ClubInfo { Name = "club", OwnerId = userIds[OTHER] });
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();
        var clubId = await ctx.GetTable<ClubInfo>().Select(static x => x.Id).SingleAsyncLinqToDB();
        await ctx.GetTable<DiscordUser>().Where(static x => x.UserId == FLUXER).Set(static x => x.ClubId, clubId).UpdateAsync();
        ctx.Add(new ClubBans { ClubId = clubId, UserId = userIds[DISCORD] });
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();

        // A code which everybody can read stops working, also where the command does not run.
        var posted = Substitute.For<IUserMessage>();
        posted.Content.Returns($"!LINK  {(await svc.CreateCodeAsync(OTHER, "other")).ToUpperInvariant()} please");
        var postedCode = posted.Content.Split(' ')[2].ToLowerInvariant();
        Assert.That(await svc.ExecOnMessageAsync(Substitute.For<IGuild>(), posted), Is.False);
        Assert.That(await svc.CancelCodeAsync(postedCode), Is.False);

        // On one platform nobody can use a code, so the bot does not read the messages for it.
        posted.Content.Returns($".link {await svc.CreateCodeAsync(OTHER, "other")}");
        clients.HasBoth.Returns(false);
        Assert.That(await svc.ExecOnMessageAsync(Substitute.For<IGuild>(), posted), Is.False);
        Assert.That(await svc.CancelCodeAsync(posted.Content.Split(' ')[1]), Is.True);

        // A wrong code, a code of the same platform, and a member who guesses.
        var code = await svc.CreateCodeAsync(FLUXER, "flux");
        Assert.That((await svc.TakeCodeAsync(FLUXER + 1, code)).Status, Is.EqualTo(LinkCodeStatus.SamePlatform));
        for (var i = 0; i < AccountLinkService.MAX_WRONG_TRIES; i++)
            Assert.That((await svc.TakeCodeAsync(OTHER, "wrongcde")).Status, Is.EqualTo(LinkCodeStatus.Wrong));
        Assert.That((await svc.TakeCodeAsync(OTHER, code)).Status, Is.EqualTo(LinkCodeStatus.TooManyTries));

        // An unfinished game refuses the link and changes nothing.
        ctx.Add(new BlackjackStake { GuildId = FLUXER_SERVER, ChannelId = 1, UserId = FLUXER, Amount = 10, DateAdded = DateTime.UtcNow });
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();
        Assert.That(await svc.LinkAsync(FLUXER, DISCORD), Is.EqualTo(LinkResult.UnfinishedGame));
        Assert.That(await svc.GetDataAsync(FLUXER), Is.EqualTo(new LinkedData(40, 30, 5)));
        await ctx.GetTable<BlackjackStake>().DeleteAsync();

        code = await svc.CreateCodeAsync(FLUXER, "flux");
        Assert.That((await svc.TakeCodeAsync(DISCORD, code)).Code, Is.EqualTo(new LinkCode(FLUXER, "flux")));
        Assert.That(await svc.LinkAsync(FLUXER, DISCORD), Is.EqualTo(LinkResult.Linked));
        Assert.That((await svc.TakeCodeAsync(DISCORD, code)).Status, Is.EqualTo(LinkCodeStatus.Wrong));
        Assert.That(await svc.LinkAsync(FLUXER + 1, DISCORD), Is.EqualTo(LinkResult.AlreadyLinked));

        Assert.That(await svc.GetDataAsync(DISCORD), Is.EqualTo(new LinkedData(540, 930, 75)));
        Assert.That(await svc.GetDataAsync(FLUXER), Is.EqualTo(default(LinkedData)));
        Assert.That((await ctx.GetTable<CurrencyTransaction>().SingleAsyncLinqToDB()).Amount, Is.EqualTo(40));
        var fish = await ctx.GetTable<FishCatch>().OrderBy(x => x.FishId).ToListAsyncLinqToDB();
        Assert.That(fish.Select(static x => (x.UserId, x.FishId, x.Count, x.MaxStars)),
            Is.EqualTo(new[] { (DISCORD, 1, 5, 4), (DISCORD, 2, 1, 1) }));
        Assert.That((await ctx.GetTable<UserXpStats>().SingleAsyncLinqToDB()).UserId, Is.EqualTo(DISCORD));

        Assert.That(await ctx.GetTable<DiscordUser>().Where(static x => x.UserId == DISCORD).Select(static x => x.ClubId).SingleAsyncLinqToDB(),
            Is.EqualTo(clubId));
        Assert.That(await ctx.GetTable<ClubBans>().CountAsyncLinqToDB(), Is.Zero);

        var waifu = await ctx.GetTable<WaifuInfo>().SingleAsyncLinqToDB();
        Assert.That((waifu.UserId, waifu.Price, waifu.ManagerUserId), Is.EqualTo((DISCORD, 1000L, (ulong?)null)));
        var fan = await ctx.GetTable<WaifuFan>().SingleAsyncLinqToDB();
        Assert.That((fan.UserId, fan.WaifuUserId), Is.EqualTo((OTHER, DISCORD)));

        // A payout and a queue of XP which began before the link.
        await ctx.GetTable<DiscordUser>().InsertAsync(() => new DiscordUser
        {
            UserId = FLUXER, Username = "??Unknown", CurrencyAmount = 7, IsClubAdmin = false
        });
        await ctx.GetTable<UserXpStats>().InsertAsync(() => new UserXpStats { UserId = FLUXER, GuildId = FLUXER_SERVER, Xp = 3 });
        Assert.That(await svc.SettleAsync(), Is.Zero);
        Assert.That(await svc.SettleAsync(), Is.Zero);
        Assert.That((await svc.GetDataAsync(DISCORD)).Wallet, Is.EqualTo(547));
        Assert.That((await ctx.GetTable<UserXpStats>().SingleAsyncLinqToDB()).Xp, Is.EqualTo(8));

        // The translator changes the id of the member in both directions, and leaves each other id alone.
        var ids = new FluxerIdMap("fluxer.test", links);
        Assert.That((ids.ToBot(200), ids.ToFluxer(DISCORD), ids.ToBot(201), ids.ToFluxer(FLUXER + 1)),
            Is.EqualTo((DISCORD, 200UL, FLUXER + 1, 201UL)));

        // A typed Discord id comes back as it was, so it does not show the Fluxer account behind it.
        foreach (var discordId in new[] { 300000000000000000UL, 1300000000000000000UL })
        {
            links.Add(FluxerIdMap.PREFIX + discordId + 1, discordId);
            var typed = ids.TextToBot($"<@{discordId}>");
            Assert.That(typed, Is.Not.EqualTo($"<@{discordId}>"));
            Assert.That(ids.TextToFluxer(typed), Is.EqualTo($"<@{discordId}>"));
        }

        // The new session of a link has the last status of the bot, and a lost connection asks for a new session again.
        var events = new FluxerEvents(new FluxerJson(ids));
        const string RESUME = """{"op":6,"d":{"token":"t","session_id":"s","seq":1}}""";
        events.ToFluxer("""{"op":2,"d":{"token":"t","presence":{"status":"online","afk":false}}}""", out _);
        events.ToFluxer("""{"op":3,"d":{"status":"dnd","afk":false}}""", out _);
        events.ForgetSession();
        for (var i = 0; i < 2; i++)
        {
            var identify = JsonNode.Parse(events.ToFluxer(RESUME, out _))!;
            Assert.That(((int)identify["op"]!, (string?)identify["d"]!["presence"]!["status"]), Is.EqualTo((2, "dnd")));
        }

        events.ToBot("""{"op":0,"t":"READY","s":1,"d":{"user":{"id":"5"},"guilds":[]}}""");
        Assert.That((int)JsonNode.Parse(events.ToFluxer(RESUME, out _))!["op"]!, Is.EqualTo(6));
    }
}
