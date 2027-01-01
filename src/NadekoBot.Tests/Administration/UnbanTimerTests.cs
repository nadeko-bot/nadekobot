using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common;
using NadekoBot.Db.Models;
using NadekoBot.Extensions;
using NadekoBot.Modules.Administration.Services;
using NadekoBot.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Administration;

public class UnbanTimerTests
{
    private const ulong GUILD_ID = 10;
    private const ulong OTHER_GUILD_ID = 20;

    private TestDbService _db = null!;
    private MuteService _svc = null!;

    [SetUp]
    public void Setup()
    {
        _db = new TestDbService();
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var client = Substitute.For<DiscordSocketClient>();
        _svc = new MuteService(client, _db, Substitute.For<IMessageSenderService>(), new ShardData(client, creds));
    }

    [TearDown]
    public void TearDown()
        => _db.Dispose();

    private static IGuild Guild(ulong id)
    {
        var guild = Substitute.For<IGuild>();
        guild.Id.Returns(id);
        return guild;
    }

    private async Task<ulong[]> TimerUsersAsync(ulong guildId)
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<UnbanTimer>()
                        .Where(x => x.GuildId == guildId)
                        .OrderBy(x => x.UserId)
                        .Select(x => x.UserId)
                        .ToArrayAsyncLinqToDB();
    }

    [Test]
    public async Task PermanentBanAndUnban_RemoveOnlyThatUsersTimer()
    {
        var guild = Guild(GUILD_ID);
        await _svc.TimedBan(guild, 1, TimeSpan.FromDays(1), "r", 0);
        await _svc.TimedBan(guild, 2, TimeSpan.FromDays(1), "r", 0);
        await _svc.TimedBan(guild, 3, TimeSpan.FromDays(1), "r", 0);
        await _svc.TimedBan(Guild(OTHER_GUILD_ID), 1, TimeSpan.FromDays(1), "r", 0);

        await _svc.BanAsync(guild, 1, 0, "permanent");
        await guild.Received(1).AddBanAsync(1UL, 0, "permanent");
        Assert.That(await TimerUsersAsync(GUILD_ID), Is.EqualTo(new ulong[] { 2, 3 }));

        await _svc.ClearUnbanTimersAsync(GUILD_ID, [3]);
        Assert.That(await TimerUsersAsync(GUILD_ID), Is.EqualTo(new ulong[] { 2 }));
        Assert.That(await TimerUsersAsync(OTHER_GUILD_ID), Is.EqualTo(new ulong[] { 1 }));
    }

    [Test]
    public async Task UnmuteTimer_OfAMemberWhoIsNotCached_GoesOnlyWhenTheRoleIsGone()
    {
        const ulong userId = 1;
        const ulong roleId = 7;

        var role = Substitute.For<IRole>();
        role.Id.Returns(roleId);
        var guild = Guild(GUILD_ID);
        guild.GetRole(roleId).Returns(role);
        var member = Substitute.For<IGuildUser>();
        member.Id.Returns(userId);
        member.GuildId.Returns(GUILD_ID);
        member.Guild.Returns(guild);
        await _svc.SetMuteRoleAsync(GUILD_ID, roleId);

        async Task<UnmuteTimer> TimerAsync()
        {
            await using var ctx = _db.GetDbContext();
            return await ctx.GetTable<UnmuteTimer>().FirstOrDefaultAsyncLinqToDB(x => x.GuildId == GUILD_ID && x.UserId == userId);
        }

        async Task<bool> IsMutedOnJoinAsync()
        {
            await using var ctx = _db.GetDbContext();
            return await ctx.GetTable<MutedUserId>().AnyAsyncLinqToDB(x => x.GuildId == GUILD_ID && x.UserId == userId);
        }

        Task MuteAsync()
            => _svc.TimedMute(member, member, TimeSpan.Zero, MuteType.Chat);

        // A temporary error gives a later try.
        await MuteAsync();
        var due = (await TimerAsync())!;
        guild.GetUserAsync(userId, Arg.Any<CacheMode>(), Arg.Any<RequestOptions>())
             .Returns(Task.FromException<IGuildUser>(new HttpException(HttpStatusCode.ServiceUnavailable, null!)));
        await _svc.RunUnmuteTimerAsync(guild, due, due.UnmuteAt);

        var later = (await TimerAsync())!;
        Assert.That(later.UnmuteAt, Is.GreaterThan(due.UnmuteAt.AddMinutes(1)));
        Assert.That(await IsMutedOnJoinAsync(), Is.True);

        // The timer is still there while the bot takes the role away.
        guild.GetUserAsync(userId, Arg.Any<CacheMode>(), Arg.Any<RequestOptions>()).Returns(member);
        UnmuteTimer duringRemoval = null!;
        member.RemoveRoleAsync(role, Arg.Any<RequestOptions>()).Returns(async _ => duringRemoval = await TimerAsync());

        // The loop read this timer before a new mute moved it.
        await _svc.RunUnmuteTimerAsync(guild, later, due.UnmuteAt);
        Assert.That(duringRemoval, Is.Null);

        await _svc.RunUnmuteTimerAsync(guild, later, later.UnmuteAt);

        Assert.That(duringRemoval, Is.Not.Null);
        Assert.That(await TimerAsync(), Is.Null);
        Assert.That(await IsMutedOnJoinAsync(), Is.False);

        // .unmute reports the error, and the timer stays for the role.
        await MuteAsync();
        member.RemoveRoleAsync(role, Arg.Any<RequestOptions>())
              .Returns(Task.FromException(new HttpException(HttpStatusCode.Forbidden, null!)));
        Assert.ThrowsAsync<HttpException>(() => _svc.UnmuteUser(member, member, MuteType.Chat));
        Assert.That(await TimerAsync(), Is.Not.Null);

        // A member who left has no role, and does not get the mute again.
        await MuteAsync();
        guild.GetUserAsync(userId, Arg.Any<CacheMode>(), Arg.Any<RequestOptions>()).Returns((IGuildUser)null!);
        var left = (await TimerAsync())!;
        await _svc.RunUnmuteTimerAsync(guild, left, left.UnmuteAt);
        Assert.That(await TimerAsync(), Is.Null);
        Assert.That(await IsMutedOnJoinAsync(), Is.False);
    }
}
