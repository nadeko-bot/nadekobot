using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Time.Testing;
using NadekoBot.Common;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Administration;

public class SomethingOnlyChannelServiceTests
{
    private const ulong GUILD = 1;
    private const ulong CHANNEL = 2;

    private TestDbService _db = null!;
    private SomethingOnlyChannelService _svc = null!;

    [SetUp]
    public void Setup()
    {
        _db = new TestDbService();
        _svc = new SomethingOnlyChannelService(new MemoryCache(new MemoryCacheOptions()),
            Substitute.For<DiscordSocketClient>(),
            _db,
            IntentState.All);
    }

    [TearDown]
    public void TearDown()
        => _db.Dispose();

    private async Task<OnlyChannelType[]> GetRowsAsync()
    {
        await using var ctx = _db.GetDbContext();
        return await ctx.GetTable<ImageOnlyChannel>()
            .Where(x => x.ChannelId == CHANNEL)
            .Select(x => x.Type)
            .ToArrayAsyncLinqToDB();
    }

    [Test]
    public async Task Toggle_SwitchesTypeAndTurnsOff_AndForcedDisableStopsIt()
    {
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Image), Is.True);
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Link), Is.True);
        Assert.That(_svc.GetMode(GUILD, CHANNEL), Is.EqualTo(OnlyChannelType.Link));
        Assert.That(await GetRowsAsync(), Is.EqualTo(new[] { OnlyChannelType.Link }));

        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Link), Is.False);
        Assert.That(_svc.GetMode(GUILD, CHANNEL), Is.Null);
        Assert.That(await GetRowsAsync(), Is.Empty);

        await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Link);
        await _svc.DisableAsync(GUILD, CHANNEL);
        Assert.That(_svc.GetMode(GUILD, CHANNEL), Is.Null);
        Assert.That(await GetRowsAsync(), Is.Empty);

        // a mode turns the channel on or changes the mode, and never turns it off
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Image, OnlyChannelPunishment.Delete), Is.True);
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Image, OnlyChannelPunishment.Delete), Is.True);
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Link), Is.True);
        Assert.That(_svc.GetSetting(GUILD, CHANNEL),
            Is.EqualTo(new OnlyChannelSetting(GUILD, OnlyChannelType.Link, OnlyChannelPunishment.Delete)));
        Assert.That(_svc.GetSetting(GUILD + 1, CHANNEL), Is.Null);

        await using var ctx = _db.GetDbContext();
        Assert.That(await ctx.GetTable<ImageOnlyChannel>().Select(x => x.Punishment).ToArrayAsyncLinqToDB(),
            Is.EqualTo(new[] { OnlyChannelPunishment.Delete }));

        // a command-only channel always only deletes, and the same command turns it off
        await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Link, OnlyChannelPunishment.Lock);
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Command), Is.True);
        Assert.That(_svc.GetSetting(GUILD, CHANNEL),
            Is.EqualTo(new OnlyChannelSetting(GUILD, OnlyChannelType.Command, OnlyChannelPunishment.Delete)));
        Assert.That(await _svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Command), Is.False);
        Assert.That(await GetRowsAsync(), Is.Empty);
    }

    private const ulong OWNER = 7;

    private static IGuildUser Member(IGuild guild, ulong id, ulong roleId, GuildPermissions perms)
    {
        var user = Substitute.For<IGuildUser>();
        user.Id.Returns(id);
        user.Guild.Returns(guild);
        user.RoleIds.Returns(new[] { roleId });
        user.GuildPermissions.Returns(perms);
        return user;
    }

    private static IUserMessage Message(ITextChannel channel, IUser author, ulong id)
    {
        var msg = Substitute.For<IUserMessage>();
        msg.Id.Returns(id);
        msg.Channel.Returns(channel);
        msg.Author.Returns(author);
        msg.Content.Returns("hello");
        msg.Attachments.Returns(new List<IAttachment>());
        return msg;
    }

    [Test]
    public async Task CommandOnly_DeletesMessagesWhichRunNoCommand_InOneBulkCall_AndKeepsExemptOnes()
    {
        var guild = Substitute.For<IGuild>();
        guild.Id.Returns(GUILD);
        guild.OwnerId.Returns(OWNER);
        var low = Substitute.For<IRole>();
        low.Position.Returns(1);
        var high = Substitute.For<IRole>();
        high.Position.Returns(10);
        guild.GetRole(1).Returns(low);
        guild.GetRole(10).Returns(high);

        var channel = Substitute.For<ITextChannel>();
        channel.Id.Returns(CHANNEL);
        channel.GuildId.Returns(GUILD);
        channel.Guild.Returns(guild);

        var bot = Member(guild, 99, 10, GuildPermissions.None);
        bot.GetPermissions(channel).Returns(new ChannelPermissions(manageMessages: true));
        guild.GetCurrentUserAsync(Arg.Any<CacheMode>(), Arg.Any<RequestOptions>()).Returns(Task.FromResult(bot));

        var member = Member(guild, 100, 1, GuildPermissions.None);
        var admin = Member(guild, 101, 1, new GuildPermissions(administrator: true));
        var owner = Member(guild, OWNER, 1, GuildPermissions.None);
        var aboveBot = Member(guild, 102, 10, GuildPermissions.None);
        var otherBot = Member(guild, 103, 1, GuildPermissions.None);
        otherBot.IsBot.Returns(true);
        var webhook = Substitute.For<IUser>();
        webhook.IsWebhook.Returns(true);

        var time = new FakeTimeProvider();
        var svc = new SomethingOnlyChannelService(new MemoryCache(new MemoryCacheOptions()),
            Substitute.For<DiscordSocketClient>(),
            _db,
            IntentState.All,
            time);

        await svc.ToggleAsync(GUILD, CHANNEL, OnlyChannelType.Command);
        var setting = svc.GetSetting(GUILD, CHANNEL)!.Value;

        // the message must reach the command handler first
        var chat = Message(channel, member, 1000);
        Assert.That(await svc.ExecOnMessageAsync(guild, chat), Is.False);

        Assert.That(await svc.ShouldDeleteAsync(channel, chat, setting), Is.True);
        foreach (var author in new IUser[] { admin, owner, aboveBot, otherBot, webhook })
            Assert.That(await svc.ShouldDeleteAsync(channel, Message(channel, author, 2000), setting), Is.False);

        var deleted = new TaskCompletionSource<ulong[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.When(x => x.DeleteMessagesAsync(Arg.Any<IEnumerable<ulong>>(), Arg.Any<RequestOptions>()))
               .Do(ci => deleted.TrySetResult(ci.Arg<IEnumerable<ulong>>().ToArray()));

        await svc.ExecOnNoCommandAsync(guild, chat);
        await svc.ExecOnNoCommandAsync(guild, Message(channel, member, 1001));
        await svc.ExecOnNoCommandAsync(guild, chat);
        await svc.ExecOnNoCommandAsync(guild, Message(channel, admin, 1002));
        await svc.ExecOnNoCommandAsync(null, Message(channel, member, 1003));

        // the batch wait runs on the fake clock, so all messages are in the queue before it ends
        for (var i = 0; i < 1000 && !deleted.Task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.That(deleted.Task.IsCompleted, Is.True);
        var ids = await deleted.Task;
        Assert.That(ids, Is.EquivalentTo(new ulong[] { 1000, 1001 }));
        await channel.DidNotReceiveWithAnyArgs().DeleteMessageAsync(default(ulong), default);
    }
}
