#nullable enable
using System;
using System.Net;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Time.Testing;
using NadekoBot.Common;
using NadekoBot.Modules.Permissions.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace NadekoBot.Tests.Permissions;

public sealed class FilterServiceTests
{
    private const ulong GUILD = 1;
    private const ulong CHANNEL = 2;
    private const string SPAM = "join https://t.me/abc now";

    private static IGuildUser Member(ITextChannel channel, GuildPermissions guildPerms, ChannelPermissions channelPerms)
    {
        var user = Substitute.For<IGuildUser>();
        user.GuildPermissions.Returns(guildPerms);
        user.GetPermissions(channel).Returns(channelPerms);
        return user;
    }

    private static IUserMessage Message(ITextChannel channel, IUser author, string content)
    {
        var msg = Substitute.For<IUserMessage>();
        msg.Channel.Returns(channel);
        msg.Author.Returns(author);
        msg.Content.Returns(content);
        msg.ForwardedMessages.Returns(Array.Empty<MessageSnapshot>());
        return msg;
    }

    [Test]
    public async Task FilteredMessage_SkipsModerators_AndIsDeletedOnlyWhenTheBotCanDelete()
    {
        using var db = new TestDbService();
        var client = Substitute.For<DiscordSocketClient>();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        var svc = new FilterService(client, db, new ShardData(client, Substitute.For<IBotCreds>()), time);

        Assert.That(await svc.ToggleFilteredWordAsync(GUILD, "*https://t.me/abc*"), Is.EqualTo(FilterWordResult.Added));
        Assert.That(await svc.ToggleServerWordFilteringAsync(GUILD), Is.True);

        var guild = Substitute.For<IGuild>();
        guild.Id.Returns(GUILD);
        var channel = Substitute.For<ITextChannel>();
        channel.Id.Returns(CHANNEL);
        channel.GuildId.Returns(GUILD);
        channel.Guild.Returns(guild);

        var bot = Member(channel, GuildPermissions.None, new ChannelPermissions(viewChannel: true, manageMessages: true));
        guild.GetCurrentUserAsync(Arg.Any<CacheMode>(), Arg.Any<RequestOptions>()).Returns(Task.FromResult(bot));

        var member = Member(channel, GuildPermissions.None, new ChannelPermissions(viewChannel: true, sendMessages: true));
        var admin = Member(channel, new GuildPermissions(administrator: true), ChannelPermissions.None);
        var mod = Member(channel, GuildPermissions.None, new ChannelPermissions(viewChannel: true, manageMessages: true));

        // the filter does not apply to Administrator or to Manage Messages in the channel
        foreach (var exempt in new[] { admin, mod })
        {
            var msg = Message(channel, exempt, SPAM);
            Assert.That(await svc.ExecOnMessageAsync(guild, msg), Is.False);
            await msg.DidNotReceiveWithAnyArgs().DeleteAsync();
        }

        Assert.That(await svc.ExecOnMessageAsync(guild, Message(channel, member, "hello")), Is.False);

        var deleted = Message(channel, member, SPAM);
        Assert.That(await svc.ExecOnMessageAsync(guild, deleted), Is.True);
        await deleted.ReceivedWithAnyArgs(1).DeleteAsync();

        // without Manage Messages the bot sends no delete, which Discord would answer with 403
        bot.GetPermissions(channel).Returns(new ChannelPermissions(viewChannel: true));
        var noPerm = Message(channel, member, SPAM);
        Assert.That(await svc.ExecOnMessageAsync(guild, noPerm), Is.True);
        await noPerm.DidNotReceiveWithAnyArgs().DeleteAsync();

        bot.GetPermissions(channel).Returns(new ChannelPermissions(viewChannel: true, manageMessages: true));
        bot.TimedOutUntil.Returns(time.GetUtcNow().AddMinutes(5));
        var timedOut = Message(channel, member, SPAM);
        Assert.That(await svc.ExecOnMessageAsync(guild, timedOut), Is.True);
        await timedOut.DidNotReceiveWithAnyArgs().DeleteAsync();

        time.Advance(TimeSpan.FromMinutes(5));
        var afterTimeout = Message(channel, member, SPAM);
        Assert.That(await svc.ExecOnMessageAsync(guild, afterTimeout), Is.True);
        await afterTimeout.ReceivedWithAnyArgs(1).DeleteAsync();

        // a failed delete still stops the message
        foreach (var error in new Exception[]
                 {
                     new HttpException(HttpStatusCode.NotFound, null),
                     new HttpException(HttpStatusCode.InternalServerError, null),
                     new TimeoutException(),
                     new OperationCanceledException(),
                 })
        {
            var failed = Message(channel, member, SPAM);
            failed.DeleteAsync(Arg.Any<RequestOptions>()).ThrowsAsync(error);
            Assert.That(await svc.ExecOnMessageAsync(guild, failed), Is.True, error.GetType().Name);
        }

        // a 403 which the cache did not predict stops the deletes in the channel for 5 minutes
        var forbidden = Message(channel, member, SPAM);
        forbidden.DeleteAsync(Arg.Any<RequestOptions>()).ThrowsAsync(new HttpException(HttpStatusCode.Forbidden, null));
        Assert.That(await svc.ExecOnMessageAsync(guild, forbidden), Is.True);
        await forbidden.ReceivedWithAnyArgs(1).DeleteAsync();

        var paused = Message(channel, member, SPAM);
        Assert.That(await svc.ExecOnMessageAsync(guild, paused), Is.True);
        await paused.DidNotReceiveWithAnyArgs().DeleteAsync();

        time.Advance(TimeSpan.FromMinutes(5));
        var resumed = Message(channel, member, SPAM);
        Assert.That(await svc.ExecOnMessageAsync(guild, resumed), Is.True);
        await resumed.ReceivedWithAnyArgs(1).DeleteAsync();
    }
}
